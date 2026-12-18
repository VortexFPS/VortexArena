using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Floating right-side Shape Builder parameter card (backlog T11 &amp; T12, overhaul plan §5 mockup 3-D).
///
/// Built on <see cref="EditorHudPanel"/> and <see cref="EditorHudStyle"/> with zero <c>_Process</c> overhead
/// (driven from <see cref="EditorHudShell.SyncShapeBuilder"/> and change-gated by
/// <see cref="ShapeBuilderSession.Version"/>). Shows:
/// <list type="bullet">
///   <item>2×5 shape selector buttons covering all 10 <see cref="EditorShapeKind"/> generators.</item>
///   <item>Axis-coloured Width / Depth / Height inputs.</item>
///   <item>Dynamic shape-specific parameter rows (Steps, Sides, Rings, Segments, Direction, Wall Thickness,
///         Opening Width/Height, Sill Height, Frame Thickness, Inner Radius, Angle, and Solid/Frame/Pillar toggles).</item>
///   <item>Live player-scale fit check badge (green / amber / red pill with plain-English message).</item>
///   <item><c>Place [Enter]</c> and <c>Cancel [Esc]</c> action buttons.</item>
/// </list>
/// </summary>
public sealed partial class EditorShapeBuilderCard : EditorHudPanel
{
    public const float BaseWidthPx = 304f;
    public const float TopOffsetPx = 104f;
    public const float RightMarginPx = 10f;

    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    private readonly bool _initialized;
    private readonly List<LineEdit> _inputs = new();
    private readonly Dictionary<EditorShapeKind, EditorHudButton> _shapeButtons = new();

    // ---- Shape selector grid ----
    private readonly GridContainer _shapeGrid;

    // ---- Dimensions (W, D, H) ----
    private readonly Label _sizeCaption;
    private readonly HBoxContainer _sizeRow;
    private readonly Label _sizeWTag;
    private readonly Label _sizeDTag;
    private readonly Label _sizeHTag;
    private readonly LineEdit _sizeW;
    private readonly LineEdit _sizeD;
    private readonly LineEdit _sizeH;

    // ---- Dynamic shape-specific rows ----
    private readonly HSeparator _paramsSeparator;
    private readonly HBoxContainer _stepsRow;
    private readonly Label _stepsLabel;
    private readonly EditorHudButton _stepsDecBtn;
    private readonly LineEdit _stepsInput;
    private readonly EditorHudButton _stepsIncBtn;
    private readonly Label _stepsNoteLabel;

    private readonly HBoxContainer _sidesRow;
    private readonly Label _sidesLabel;
    private readonly EditorHudButton _sidesDecBtn;
    private readonly LineEdit _sidesInput;
    private readonly EditorHudButton _sidesIncBtn;

    private readonly HBoxContainer _ringsRow;
    private readonly Label _ringsLabel;
    private readonly EditorHudButton _ringsDecBtn;
    private readonly LineEdit _ringsInput;
    private readonly EditorHudButton _ringsIncBtn;

    private readonly HBoxContainer _segmentsRow;
    private readonly Label _segmentsLabel;
    private readonly EditorHudButton _segmentsDecBtn;
    private readonly LineEdit _segmentsInput;
    private readonly EditorHudButton _segmentsIncBtn;

    private readonly HBoxContainer _topRadiusRow;
    private readonly Label _topRadiusLabel;
    private readonly LineEdit _topRadiusInput;

    private readonly HBoxContainer _directionRow;
    private readonly Label _directionLabel;
    private readonly EditorSegmentedControl _directionSeg;

    private readonly HBoxContainer _stairStyleRow;
    private readonly Label _stairStyleLabel;
    private readonly EditorSegmentedControl _stairStyleSeg;

    private readonly HBoxContainer _wallRow;
    private readonly Label _wallLabel;
    private readonly LineEdit _wallInput;
    private readonly EditorSegmentedControl _roomBoundsSeg;

    private readonly HBoxContainer _openingRow;
    private readonly Label _openingWLabel;
    private readonly LineEdit _openingWInput;
    private readonly Label _openingHLabel;
    private readonly LineEdit _openingHInput;

    private readonly HBoxContainer _archDepthRow;
    private readonly Label _archDepthLabel;
    private readonly LineEdit _archDepthInput;

    private readonly HBoxContainer _sillFrameRow;
    private readonly Label _sillLabel;
    private readonly LineEdit _sillInput;
    private readonly Label _frameThickLabel;
    private readonly LineEdit _frameThickInput;

    private readonly HBoxContainer _frameToggleRow;
    private readonly EditorHudButton _includeFrameBtn;

    private readonly HBoxContainer _spiralParamsRow;
    private readonly Label _angleLabel;
    private readonly LineEdit _angleInput;
    private readonly Label _innerRLabel;
    private readonly LineEdit _innerRInput;

    private readonly HBoxContainer _spiralTogglesRow;
    private readonly EditorHudButton _clockwiseBtn;
    private readonly EditorHudButton _pillarBtn;

    // ---- Fit check & Footer actions ----
    private readonly HSeparator _footerSeparator;
    private readonly EditorHudChip _fitBadge;
    private readonly HBoxContainer _footerRow;
    private readonly EditorHudButton _placeBtn;
    private readonly EditorHudButton _cancelBtn;

    // ---- Sync state ----
    private ShapeBuilderSession? _session;
    private int _lastSyncedVersion = -1;
    private bool _lastInspectorVisible;
    private bool _suppressCallbacks;

    public EditorShapeBuilderCard() : this(null, null)
    {
    }

    public EditorShapeBuilderCard(Action? onCommit, Action? onCancel)
    {
        CommitRequested = onCommit;
        CancelRequested = onCancel;

        PanelId = "editor.shape_builder";
        Name = "EditorShapeBuilderCard";
        Visible = false;

        AnchorLeft = 1f;
        AnchorRight = 1f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        GrowHorizontal = GrowDirection.Begin;
        GrowVertical = GrowDirection.End;

        SetRaised(true);
        ConfigureHeader(
            "Build Shape",
            EditorIconId.ToolBrush,
            collapsible: false,
            closable: true,
            onClose: () => CancelRequested?.Invoke());

        // ---- 2x5 shape selector grid ----
        _shapeGrid = new GridContainer
        {
            Name = "ShapeGrid",
            Columns = 5,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_shapeGrid);

        IReadOnlyList<EditorShapeKind> allShapes = VmapShapeBuilders.AllShapes;
        for (int i = 0; i < allShapes.Count; i++)
        {
            EditorShapeKind kind = allShapes[i];
            var btn = new EditorHudButton(
                VmapShapeBuilders.ShortLabel(kind),
                icon: null,
                keyHint: null,
                compact: true,
                scale: HudScale)
            {
                Name = $"Shape_{kind}",
                TooltipText = VmapShapeBuilders.DisplayName(kind),
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
            };
            btn.Pressed += () => OnShapeSelected(kind);
            _shapeGrid.AddChild(btn);
            _shapeButtons[kind] = btn;
        }

        // ---- Dimensions (W, D, H) ----
        _sizeCaption = MakeCaption("Size (u)", "Outer footprint width (X), depth (Y), and height (Z) in Quake units");
        Body.AddChild(_sizeCaption);

        _sizeRow = new HBoxContainer { Name = "SizeRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_sizeRow);

        (_sizeWTag, _sizeW) = BuildAxisField(_sizeRow, "W", EditorHudPalette.AxisX, "Width along X (u)", ApplySizeInputs);
        (_sizeDTag, _sizeD) = BuildAxisField(_sizeRow, "D", EditorHudPalette.AxisY, "Depth along Y (u)", ApplySizeInputs);
        (_sizeHTag, _sizeH) = BuildAxisField(_sizeRow, "H", EditorHudPalette.AxisZ, "Height along Z (u)", ApplySizeInputs);

        _paramsSeparator = new HSeparator { MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_paramsSeparator);

        // ---- Steps (StraightStairs / SpiralStairs) ----
        (_stepsRow, _stepsLabel, _stepsDecBtn, _stepsInput, _stepsIncBtn) = BuildIntStepperRow(
            "StepsRow", "Steps", "Number of steps", () => StepInt(s => s with { StepCount = Math.Clamp(s.StepCount - 1, 1, 64) }),
            () => StepInt(s => s with { StepCount = Math.Clamp(s.StepCount + 1, 1, 64) }), ApplyStepInput);
        _stepsNoteLabel = new Label
        {
            Name = "StepsNote",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _stepsRow.AddChild(_stepsNoteLabel);
        Body.AddChild(_stepsRow);

        // ---- Sides (Cylinder / Cone / Sphere / Spiral pillar) ----
        (_sidesRow, _sidesLabel, _sidesDecBtn, _sidesInput, _sidesIncBtn) = BuildIntStepperRow(
            "SidesRow", "Sides", "Radial side count (3–32)",
            () => StepInt(s => s with { Sides = Math.Clamp(s.Sides - 1, 3, 32) }),
            () => StepInt(s => s with { Sides = Math.Clamp(s.Sides + 1, 3, 32) }), ApplySidesInput);
        Body.AddChild(_sidesRow);

        // ---- Rings (Sphere) ----
        (_ringsRow, _ringsLabel, _ringsDecBtn, _ringsInput, _ringsIncBtn) = BuildIntStepperRow(
            "RingsRow", "Rings", "Latitude band count (2–16)",
            () => StepInt(s => s with { Rings = Math.Clamp(s.Rings - 1, 2, 16) }),
            () => StepInt(s => s with { Rings = Math.Clamp(s.Rings + 1, 2, 16) }), ApplyRingsInput);
        Body.AddChild(_ringsRow);

        // ---- Segments (Arch) ----
        (_segmentsRow, _segmentsLabel, _segmentsDecBtn, _segmentsInput, _segmentsIncBtn) = BuildIntStepperRow(
            "SegmentsRow", "Segments", "Number of arch segments (2–24)",
            () => StepInt(s => s with { Segments = Math.Clamp(s.Segments - 1, 2, 24) }),
            () => StepInt(s => s with { Segments = Math.Clamp(s.Segments + 1, 2, 24) }), ApplySegmentsInput);
        Body.AddChild(_segmentsRow);

        // ---- Top Radius (Cone) ----
        _topRadiusRow = new HBoxContainer { Name = "TopRadiusRow", MouseFilter = MouseFilterEnum.Ignore };
        _topRadiusLabel = MakeRowLabel("Top Radius");
        _topRadiusInput = BuildNumericInput("0 = pointed cone; >0 = truncated frustum", ApplyTopRadiusInput);
        _topRadiusRow.AddChild(_topRadiusLabel);
        _topRadiusRow.AddChild(_topRadiusInput);
        Body.AddChild(_topRadiusRow);

        // ---- Cardinal Direction (+X / +Y / -X / -Y) ----
        _directionRow = new HBoxContainer { Name = "DirectionRow", MouseFilter = MouseFilterEnum.Ignore };
        _directionLabel = MakeRowLabel("Direction");
        _directionSeg = new EditorSegmentedControl { Name = "DirectionSeg" };
        _directionSeg.SetItems(new[]
        {
            new EditorSegmentItem("0", "+X", Tooltip: "Face / climb toward +X"),
            new EditorSegmentItem("1", "+Y", Tooltip: "Face / climb toward +Y"),
            new EditorSegmentItem("2", "-X", Tooltip: "Face / climb toward -X"),
            new EditorSegmentItem("3", "-Y", Tooltip: "Face / climb toward -Y"),
        });
        _directionSeg.SelectionChanged += id =>
        {
            if (!_suppressCallbacks && int.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dir))
                UpdateCurrentSpec(s => s with { Direction = dir, Rotation = 0f });
        };
        _directionRow.AddChild(_directionLabel);
        _directionRow.AddChild(_directionSeg);
        Body.AddChild(_directionRow);

        // ---- StraightStairs Solid / Open underside ----
        _stairStyleRow = new HBoxContainer { Name = "StairStyleRow", MouseFilter = MouseFilterEnum.Ignore };
        _stairStyleLabel = MakeRowLabel("Style");
        _stairStyleSeg = new EditorSegmentedControl { Name = "StairStyleSeg" };
        _stairStyleSeg.SetItems(new[]
        {
            new EditorSegmentItem("solid", "Solid", Tooltip: "Steps fill cleanly to the floor"),
            new EditorSegmentItem("open", "Open", Tooltip: "Floating step treads"),
        });
        _stairStyleSeg.SelectionChanged += id =>
        {
            if (!_suppressCallbacks)
                UpdateCurrentSpec(s => s with { SolidUnderside = id == "solid" });
        };
        _stairStyleRow.AddChild(_stairStyleLabel);
        _stairStyleRow.AddChild(_stairStyleSeg);
        Body.AddChild(_stairStyleRow);

        // ---- HollowRoom Wall Thickness + Exterior/Interior bounds ----
        _wallRow = new HBoxContainer { Name = "WallRow", MouseFilter = MouseFilterEnum.Ignore };
        _wallLabel = MakeRowLabel("Wall (u)");
        _wallInput = BuildNumericInput("Slab thickness for floor, ceiling, and walls", ApplyWallThicknessInput);
        _roomBoundsSeg = new EditorSegmentedControl { Name = "RoomBoundsSeg" };
        _roomBoundsSeg.SetItems(new[]
        {
            new EditorSegmentItem("ext", "Exterior", Tooltip: "Size specifies exterior room bounds"),
            new EditorSegmentItem("int", "Interior", Tooltip: "Size specifies exact interior void"),
        });
        _roomBoundsSeg.SelectionChanged += id =>
        {
            if (!_suppressCallbacks)
                UpdateCurrentSpec(s => s with { BoundsAreInterior = id == "int" });
        };
        _wallRow.AddChild(_wallLabel);
        _wallRow.AddChild(_wallInput);
        _wallRow.AddChild(_roomBoundsSeg);
        Body.AddChild(_wallRow);

        // ---- Opening Width & Height (Arch / CutOpening) ----
        _openingRow = new HBoxContainer { Name = "OpeningRow", MouseFilter = MouseFilterEnum.Ignore };
        _openingWLabel = MakeCompactTag("Open W");
        _openingWInput = BuildNumericInput("Clear opening width in Quake units", ApplyOpeningInputs);
        _openingHLabel = MakeCompactTag("Open H");
        _openingHInput = BuildNumericInput("Clear opening height in Quake units", ApplyOpeningInputs);
        _openingRow.AddChild(_openingWLabel);
        _openingRow.AddChild(_openingWInput);
        _openingRow.AddChild(_openingHLabel);
        _openingRow.AddChild(_openingHInput);
        Body.AddChild(_openingRow);

        // ---- Arch Depth ----
        _archDepthRow = new HBoxContainer { Name = "ArchDepthRow", MouseFilter = MouseFilterEnum.Ignore };
        _archDepthLabel = MakeRowLabel("Thickness");
        _archDepthInput = BuildNumericInput("Arch through-wall thickness in Quake units", ApplyArchDepthInput);
        _archDepthRow.AddChild(_archDepthLabel);
        _archDepthRow.AddChild(_archDepthInput);
        Body.AddChild(_archDepthRow);

        // ---- CutOpening Sill Height & Frame Thickness ----
        _sillFrameRow = new HBoxContainer { Name = "SillFrameRow", MouseFilter = MouseFilterEnum.Ignore };
        _sillLabel = MakeCompactTag("Sill");
        _sillInput = BuildNumericInput("0 = doorway; >0 = window sill height above floor", ApplySillFrameInputs);
        _frameThickLabel = MakeCompactTag("Frame");
        _frameThickInput = BuildNumericInput("Trim frame width around opening", ApplySillFrameInputs);
        _sillFrameRow.AddChild(_sillLabel);
        _sillFrameRow.AddChild(_sillInput);
        _sillFrameRow.AddChild(_frameThickLabel);
        _sillFrameRow.AddChild(_frameThickInput);
        Body.AddChild(_sillFrameRow);

        // ---- CutOpening Include Frame toggle ----
        _frameToggleRow = new HBoxContainer { Name = "FrameToggleRow", MouseFilter = MouseFilterEnum.Ignore };
        _includeFrameBtn = new EditorHudButton("Include Frame (3/4-sided)", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Build surrounding jambs, lintel, and window sill brushes",
        };
        _includeFrameBtn.Pressed += () => UpdateCurrentSpec(s => s with { IncludeFrame = !s.IncludeFrame });
        _frameToggleRow.AddChild(_includeFrameBtn);
        Body.AddChild(_frameToggleRow);

        // ---- SpiralStairs Angle & Inner Radius ----
        _spiralParamsRow = new HBoxContainer { Name = "SpiralParamsRow", MouseFilter = MouseFilterEnum.Ignore };
        _angleLabel = MakeCompactTag("Angle°");
        _angleInput = BuildNumericInput("Total spiral sweep angle in degrees (15–1080)", ApplySpiralInputs);
        _innerRLabel = MakeCompactTag("Inner R");
        _innerRInput = BuildNumericInput("Center hole / pillar radius in Quake units", ApplySpiralInputs);
        _spiralParamsRow.AddChild(_angleLabel);
        _spiralParamsRow.AddChild(_angleInput);
        _spiralParamsRow.AddChild(_innerRLabel);
        _spiralParamsRow.AddChild(_innerRInput);
        Body.AddChild(_spiralParamsRow);

        // ---- SpiralStairs Toggles ----
        _spiralTogglesRow = new HBoxContainer { Name = "SpiralTogglesRow", MouseFilter = MouseFilterEnum.Ignore };
        _clockwiseBtn = new EditorHudButton("Clockwise", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Toggle spiral climb direction (CCW / CW)",
        };
        _clockwiseBtn.Pressed += () => UpdateCurrentSpec(s => s with { Clockwise = !s.Clockwise });
        _pillarBtn = new EditorHudButton("Center Pillar", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Include cylindrical central support column",
        };
        _pillarBtn.Pressed += () => UpdateCurrentSpec(s => s with { IncludeCenterPillar = !s.IncludeCenterPillar });
        _spiralTogglesRow.AddChild(_clockwiseBtn);
        _spiralTogglesRow.AddChild(_pillarBtn);
        Body.AddChild(_spiralTogglesRow);

        // ---- Live Fit Check Badge ----
        _footerSeparator = new HSeparator { MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_footerSeparator);

        _fitBadge = new EditorHudChip(
            text: "Ready",
            tone: EditorTone.Good,
            icon: EditorIconId.StatusOk,
            onClick: null,
            filled: false,
            scale: HudScale)
        {
            Name = "FitBadge",
            Flat = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        Body.AddChild(_fitBadge);

        // ---- Footer Place / Cancel Buttons ----
        _footerRow = new HBoxContainer { Name = "FooterRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_footerRow);

        _placeBtn = new EditorHudButton("Place", EditorIconId.StatusOk, keyHint: "Enter", compact: false, scale: HudScale)
        {
            Name = "PlaceButton",
            Role = EditorButtonRole.Primary,
            IsActive = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Commit shape into map as one undoable op (Enter)",
        };
        _placeBtn.Pressed += () => CommitRequested?.Invoke();
        _footerRow.AddChild(_placeBtn);

        _cancelBtn = new EditorHudButton("Cancel", EditorIconId.Close, keyHint: "Esc", compact: false, scale: HudScale)
        {
            Name = "CancelButton",
            SizeFlagsHorizontal = SizeFlags.ShrinkEnd,
            TooltipText = "Discard preview ghost (Esc)",
        };
        _cancelBtn.Pressed += () => CancelRequested?.Invoke();
        _footerRow.AddChild(_cancelBtn);

        _initialized = true;
        ApplyCardStyling();
    }

    /// <summary>Invoked when the mapper clicks <c>Place [Enter]</c>.</summary>
    public Action? CommitRequested { get; set; }

    /// <summary>Invoked when the mapper clicks <c>Cancel [Esc]</c> or the header close button.</summary>
    public Action? CancelRequested { get; set; }

    /// <summary>True when any numeric input inside this card currently holds keyboard focus.</summary>
    public bool HasTextInputFocus
    {
        get
        {
            for (int i = 0; i < _inputs.Count; i++)
                if (_inputs[i].HasFocus())
                    return true;
            return false;
        }
    }

    /// <summary>True while a shape builder session is actively open on screen.</summary>
    public bool IsCardActive => _session is { IsActive: true };

    /// <summary>Hide the card and clear cached sync state.</summary>
    public void Clear()
    {
        _session = null;
        _lastSyncedVersion = -1;
        Visible = false;
    }

    /// <summary>
    /// Change-gated sync called from <see cref="EditorHudShell.SyncShapeBuilder"/>.
    /// Zero work on steady frames when <see cref="ShapeBuilderSession.Version"/> is unchanged.
    /// </summary>
    public void Sync(ShapeBuilderSession? session, bool inspectorVisible)
    {
        if (session is null || !session.IsActive)
        {
            if (Visible || _session is not null)
                Clear();
            return;
        }

        _session = session;
        bool layoutChanged = _lastInspectorVisible != inspectorVisible;
        bool dataChanged = _lastSyncedVersion != session.Version;

        if (!Visible)
        {
            Visible = true;
            layoutChanged = true;
            dataChanged = true;
        }

        if (layoutChanged)
        {
            _lastInspectorVisible = inspectorVisible;
            UpdateLayoutOffsets();
        }

        if (!dataChanged)
            return;

        _lastSyncedVersion = session.Version;
        ApplySessionToControls(session);
        SyncInteractivity();
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (_initialized)
            ApplyCardStyling();
    }

    private void ApplySessionToControls(ShapeBuilderSession session)
    {
        _suppressCallbacks = true;
        try
        {
            ShapeBuilderSpec spec = session.Spec;
            EditorShapeKind kind = spec.Kind;

            SetHeaderTitle(kind == EditorShapeKind.CutOpening
                ? "Cut Opening"
                : $"Build {VmapShapeBuilders.DisplayName(kind)}");

            foreach ((EditorShapeKind k, EditorHudButton btn) in _shapeButtons)
                btn.IsActive = k == kind;

            System.Numerics.Vector3 size = spec.Size;
            SetInputIfUnfocused(_sizeW, Fmt(size.X));
            SetInputIfUnfocused(_sizeD, Fmt(size.Y));
            SetInputIfUnfocused(_sizeH, Fmt(size.Z));

            // Toggle shape-specific parameter rows cleanly without recreating controls.
            _stepsRow.Visible = kind is EditorShapeKind.StraightStairs or EditorShapeKind.SpiralStairs;
            _sidesRow.Visible = kind is EditorShapeKind.Cylinder or EditorShapeKind.Cone or EditorShapeKind.Sphere or EditorShapeKind.SpiralStairs;
            _ringsRow.Visible = kind == EditorShapeKind.Sphere;
            _segmentsRow.Visible = kind == EditorShapeKind.Arch;
            _topRadiusRow.Visible = kind == EditorShapeKind.Cone;
            _directionRow.Visible = kind is EditorShapeKind.Ramp or EditorShapeKind.StraightStairs
                or EditorShapeKind.Arch or EditorShapeKind.SpiralStairs or EditorShapeKind.CutOpening;
            _stairStyleRow.Visible = kind == EditorShapeKind.StraightStairs;
            _wallRow.Visible = kind == EditorShapeKind.HollowRoom;
            _openingRow.Visible = kind is EditorShapeKind.Arch or EditorShapeKind.CutOpening;
            _archDepthRow.Visible = kind == EditorShapeKind.Arch;
            _sillFrameRow.Visible = kind == EditorShapeKind.CutOpening;
            _frameToggleRow.Visible = kind == EditorShapeKind.CutOpening;
            _spiralParamsRow.Visible = kind == EditorShapeKind.SpiralStairs;
            _spiralTogglesRow.Visible = kind == EditorShapeKind.SpiralStairs;
            _paramsSeparator.Visible = kind != EditorShapeKind.Box;

            if (_stepsRow.Visible)
            {
                int steps = kind == EditorShapeKind.SpiralStairs
                    ? Math.Clamp(spec.StepCount, 2, 64)
                    : Math.Clamp(spec.StepCount, 1, 64);
                SetInputIfUnfocused(_stepsInput, steps.ToString(CultureInfo.InvariantCulture));
                float riser = size.Z / Math.Max(1, steps);
                _stepsNoteLabel.Text = $"{Fmt(riser)}u high";
            }

            if (_sidesRow.Visible)
                SetInputIfUnfocused(_sidesInput, Math.Clamp(spec.Sides, 3, 32).ToString(CultureInfo.InvariantCulture));

            if (_ringsRow.Visible)
                SetInputIfUnfocused(_ringsInput, Math.Clamp(spec.Rings, 2, 16).ToString(CultureInfo.InvariantCulture));

            if (_segmentsRow.Visible)
                SetInputIfUnfocused(_segmentsInput, Math.Clamp(spec.Segments, 2, 24).ToString(CultureInfo.InvariantCulture));

            if (_topRadiusRow.Visible)
                SetInputIfUnfocused(_topRadiusInput, Fmt(spec.TopRadius));

            if (_directionRow.Visible)
                _directionSeg.Select(spec.NormalizedDirection.ToString(CultureInfo.InvariantCulture), notify: false);

            if (_stairStyleRow.Visible)
                _stairStyleSeg.Select(spec.SolidUnderside ? "solid" : "open", notify: false);

            if (_wallRow.Visible)
            {
                SetInputIfUnfocused(_wallInput, Fmt(spec.WallThickness));
                _roomBoundsSeg.Select(spec.BoundsAreInterior ? "int" : "ext", notify: false);
            }

            if (_openingRow.Visible)
            {
                float span = (spec.NormalizedDirection & 1) == 0 ? size.X : size.Y;
                float openW = spec.OpeningWidth > 0.01f ? spec.OpeningWidth : (kind == EditorShapeKind.Arch ? span * 0.6f : span);
                float openH = spec.OpeningHeight > 0.01f ? spec.OpeningHeight : (kind == EditorShapeKind.Arch ? size.Z * 0.7f : size.Z);
                SetInputIfUnfocused(_openingWInput, Fmt(openW));
                SetInputIfUnfocused(_openingHInput, Fmt(openH));
            }

            if (_archDepthRow.Visible)
            {
                float depth = spec.Thickness >= VmapShapeBuilders.MinExtent
                    ? spec.Thickness
                    : ((spec.NormalizedDirection & 1) == 1 ? size.X : size.Y);
                SetInputIfUnfocused(_archDepthInput, Fmt(depth));
            }

            if (_sillFrameRow.Visible)
            {
                SetInputIfUnfocused(_sillInput, Fmt(spec.SillHeight));
                SetInputIfUnfocused(_frameThickInput, Fmt(spec.FrameThickness));
                _includeFrameBtn.IsActive = spec.IncludeFrame;
                _includeFrameBtn.SetLabel(spec.SillHeight > 0.01f ? "4-Sided Window Frame" : "3-Sided Door Frame");
            }

            if (_spiralParamsRow.Visible)
            {
                SetInputIfUnfocused(_angleInput, Fmt(spec.TotalAngleDeg));
                SetInputIfUnfocused(_innerRInput, Fmt(spec.InnerRadius));
                _clockwiseBtn.IsActive = spec.Clockwise;
                _pillarBtn.IsActive = spec.IncludeCenterPillar;
            }

            // Update fit check pill
            ShapeFitReport fit = session.FitReport;
            (EditorTone tone, EditorIconId icon) = fit.Verdict switch
            {
                ShapeFitVerdict.Ok => (EditorTone.Good, EditorIconId.StatusOk),
                ShapeFitVerdict.Caution => (EditorTone.Warn, EditorIconId.StatusWarning),
                _ => (EditorTone.Bad, EditorIconId.StatusError),
            };
            _fitBadge.SetTone(tone, filled: false);
            _fitBadge.SetIcon(icon);
            _fitBadge.SetText(fit.Summary);
            _fitBadge.TooltipText = fit.Detail ?? fit.Summary;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    private void OnShapeSelected(EditorShapeKind kind)
    {
        if (_session is null)
            return;
        _session.SetKind(kind);
    }

    private void StepInt(Func<ShapeBuilderSpec, ShapeBuilderSpec> mutate)
        => UpdateCurrentSpec(mutate);

    private void UpdateCurrentSpec(Func<ShapeBuilderSpec, ShapeBuilderSpec> mutate)
    {
        if (_session is null || !_session.IsActive)
            return;
        _session.UpdateSpec(mutate(_session.Spec));
    }

    private void ApplySizeInputs()
    {
        if (_suppressCallbacks || _session is null || !_session.IsActive)
            return;
        System.Numerics.Vector3 cur = _session.Spec.Size;
        float w = TryParseFloat(_sizeW.Text, cur.X);
        float d = TryParseFloat(_sizeD.Text, cur.Y);
        float h = TryParseFloat(_sizeH.Text, cur.Z);
        _session.SetSize(w, d, h);
    }

    private void ApplyStepInput()
    {
        if (_suppressCallbacks || _session is null)
            return;
        int minSteps = _session.Spec.Kind == EditorShapeKind.SpiralStairs ? 2 : 1;
        if (int.TryParse(_stepsInput.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            UpdateCurrentSpec(s => s with { StepCount = Math.Clamp(n, minSteps, 64) });
    }

    private void ApplySidesInput()
    {
        if (_suppressCallbacks || _session is null)
            return;
        if (int.TryParse(_sidesInput.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            UpdateCurrentSpec(s => s with { Sides = Math.Clamp(n, 3, 32) });
    }

    private void ApplyRingsInput()
    {
        if (_suppressCallbacks || _session is null)
            return;
        if (int.TryParse(_ringsInput.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            UpdateCurrentSpec(s => s with { Rings = Math.Clamp(n, 2, 16) });
    }

    private void ApplySegmentsInput()
    {
        if (_suppressCallbacks || _session is null)
            return;
        if (int.TryParse(_segmentsInput.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            UpdateCurrentSpec(s => s with { Segments = Math.Clamp(n, 2, 24) });
    }

    private void ApplyTopRadiusInput()
    {
        if (_suppressCallbacks || _session is null)
            return;
        float v = MathF.Max(0f, TryParseFloat(_topRadiusInput.Text, _session.Spec.TopRadius));
        UpdateCurrentSpec(s => s with { TopRadius = v });
    }

    private void ApplyWallThicknessInput()
    {
        if (_suppressCallbacks || _session is null)
            return;
        float v = MathF.Max(1f, TryParseFloat(_wallInput.Text, _session.Spec.WallThickness));
        UpdateCurrentSpec(s => s with { WallThickness = v });
    }

    private void ApplyOpeningInputs()
    {
        if (_suppressCallbacks || _session is null)
            return;
        float w = MathF.Max(1f, TryParseFloat(_openingWInput.Text, _session.Spec.OpeningWidth));
        float h = MathF.Max(1f, TryParseFloat(_openingHInput.Text, _session.Spec.OpeningHeight));
        UpdateCurrentSpec(s => s with { OpeningWidth = w, OpeningHeight = h });
    }

    private void ApplyArchDepthInput()
    {
        if (_suppressCallbacks || _session is null)
            return;
        float d = MathF.Max(1f, TryParseFloat(_archDepthInput.Text, _session.Spec.Thickness));
        UpdateCurrentSpec(s => s with { Thickness = d });
    }

    private void ApplySillFrameInputs()
    {
        if (_suppressCallbacks || _session is null)
            return;
        float sill = MathF.Max(0f, TryParseFloat(_sillInput.Text, _session.Spec.SillHeight));
        float ft = MathF.Max(1f, TryParseFloat(_frameThickInput.Text, _session.Spec.FrameThickness));
        UpdateCurrentSpec(s => s with { SillHeight = sill, FrameThickness = ft });
    }

    private void ApplySpiralInputs()
    {
        if (_suppressCallbacks || _session is null)
            return;
        float angle = Math.Clamp(TryParseFloat(_angleInput.Text, _session.Spec.TotalAngleDeg), 15f, 1080f);
        float innerR = MathF.Max(0f, TryParseFloat(_innerRInput.Text, _session.Spec.InnerRadius));
        UpdateCurrentSpec(s => s with { TotalAngleDeg = angle, InnerRadius = innerR });
    }

    private void ApplyCardStyling()
    {
        float s = HudScale;
        int sep = EditorHudStyle.Px(4, s);
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s);

        UpdateLayoutOffsets();

        _shapeGrid.AddThemeConstantOverride(PropHSeparation, sep);
        _shapeGrid.AddThemeConstantOverride(PropVSeparation, sep);
        foreach (EditorHudButton btn in _shapeButtons.Values)
            btn.HudScale = s;

        StyleCaption(_sizeCaption, captionPx);
        _sizeRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        StyleAxisTag(_sizeWTag, EditorHudPalette.AxisX, captionPx);
        StyleAxisTag(_sizeDTag, EditorHudPalette.AxisY, captionPx);
        StyleAxisTag(_sizeHTag, EditorHudPalette.AxisZ, captionPx);

        foreach (HBoxContainer row in new[]
        {
            _stepsRow, _sidesRow, _ringsRow, _segmentsRow, _topRadiusRow,
            _directionRow, _stairStyleRow, _wallRow, _openingRow, _archDepthRow,
            _sillFrameRow, _frameToggleRow, _spiralParamsRow, _spiralTogglesRow, _footerRow,
        })
        {
            row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        }

        foreach (Label lbl in new[]
        {
            _stepsLabel, _sidesLabel, _ringsLabel, _segmentsLabel, _topRadiusLabel,
            _directionLabel, _stairStyleLabel, _wallLabel, _openingWLabel, _openingHLabel,
            _archDepthLabel, _sillLabel, _frameThickLabel, _angleLabel, _innerRLabel,
        })
        {
            lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        }

        _stepsNoteLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _stepsNoteLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Info);

        int inputH = EditorHudStyle.Px(24, s);
        foreach (LineEdit input in _inputs)
        {
            input.CustomMinimumSize = new Vector2(EditorHudStyle.Px(46, s), inputH);
            input.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            if (EditorHudStyle.MonoFont is { } mono)
                input.AddThemeFontOverride(EditorHudStyle.PropFont, mono);
        }

        foreach (EditorHudButton btn in new[]
        {
            _stepsDecBtn, _stepsIncBtn, _sidesDecBtn, _sidesIncBtn,
            _ringsDecBtn, _ringsIncBtn, _segmentsDecBtn, _segmentsIncBtn,
            _includeFrameBtn, _clockwiseBtn, _pillarBtn, _placeBtn, _cancelBtn,
        })
        {
            btn.HudScale = s;
        }

        _directionSeg.HudScale = s;
        _stairStyleSeg.HudScale = s;
        _roomBoundsSeg.HudScale = s;
        _fitBadge.HudScale = s;
    }

    private void UpdateLayoutOffsets()
    {
        float s = HudScale;
        float width = EditorHudStyle.Px(BaseWidthPx, s);
        float rightInset = _lastInspectorVisible
            ? EditorHudStyle.Px(RightMarginPx + EditorInspectorPanel.BaseWidthPx + 10f, s)
            : EditorHudStyle.Px(RightMarginPx, s);
        float top = EditorHudStyle.Px(TopOffsetPx, s);

        OffsetRight = -rightInset;
        OffsetLeft = -(rightInset + width);
        OffsetTop = top;
        OffsetBottom = top;
        CustomMinimumSize = new Vector2(width, 0f);
    }

    private (Label Tag, LineEdit Input) BuildAxisField(
        HBoxContainer parent,
        string tag,
        Color color,
        string tooltip,
        Action onCommit)
    {
        var label = new Label
        {
            Text = tag,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        parent.AddChild(label);

        LineEdit input = BuildNumericInput(tooltip, onCommit);
        parent.AddChild(input);
        return (label, input);
    }

    private (HBoxContainer Row, Label Label, EditorHudButton Dec, LineEdit Input, EditorHudButton Inc)
        BuildIntStepperRow(
            string name,
            string title,
            string tooltip,
            Action onDec,
            Action onInc,
            Action onCommit)
    {
        var row = new HBoxContainer { Name = name, MouseFilter = MouseFilterEnum.Ignore };
        Label lbl = MakeRowLabel(title);
        var dec = new EditorHudButton("-", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            TooltipText = $"Decrease {title.ToLowerInvariant()}",
        };
        dec.Pressed += onDec;

        LineEdit input = BuildNumericInput(tooltip, onCommit);
        input.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;

        var inc = new EditorHudButton("+", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            TooltipText = $"Increase {title.ToLowerInvariant()}",
        };
        inc.Pressed += onInc;

        row.AddChild(lbl);
        row.AddChild(dec);
        row.AddChild(input);
        row.AddChild(inc);
        return (row, lbl, dec, input, inc);
    }

    private LineEdit BuildNumericInput(string tooltip, Action onCommit)
    {
        var edit = new LineEdit
        {
            TooltipText = tooltip,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = HorizontalAlignment.Right,
            SelectAllOnFocus = true,
        };
        edit.TextSubmitted += _ =>
        {
            onCommit();
            edit.ReleaseFocus();
        };
        edit.FocusExited += onCommit;
        _inputs.Add(edit);
        return edit;
    }

    private static Label MakeCaption(string text, string tooltip) => new()
    {
        Text = text,
        TooltipText = tooltip,
        VerticalAlignment = VerticalAlignment.Center,
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private static Label MakeRowLabel(string text) => new()
    {
        Text = text,
        CustomMinimumSize = new Vector2(72f, 0f),
        VerticalAlignment = VerticalAlignment.Center,
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private static Label MakeCompactTag(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center,
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private static void StyleCaption(Label label, int fontPx)
    {
        label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        if (EditorHudStyle.BoldFont is { } bold)
            label.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
    }

    private static void StyleAxisTag(Label label, Color color, int fontPx)
    {
        label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        if (EditorHudStyle.BoldFont is { } bold)
            label.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
    }

    private static void SetInputIfUnfocused(LineEdit input, string text)
    {
        if (!input.HasFocus() && !string.Equals(input.Text, text, StringComparison.Ordinal))
            input.Text = text;
    }

    private static float TryParseFloat(string raw, float fallback)
        => float.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v)
            ? v
            : fallback;

    private static string Fmt(float v)
        => MathF.Abs(v - MathF.Round(v)) < 0.05f
            ? MathF.Round(v).ToString("0", CultureInfo.InvariantCulture)
            : v.ToString("0.#", CultureInfo.InvariantCulture);
}
