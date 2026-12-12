using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Decor;

/// <summary>
/// Step 3 ("Refine") panel host for the Decorate workspace (backlog D16 + D3, overhaul plan §11.3, Mockup 9).
///
/// <para>Hosts two docked <see cref="EditorHudPanel"/> cards over the live 3D preview:</para>
/// <list type="bullet">
///   <item><b>Left — Room Card, D3 Mask Paint Tool &amp; Orphaned Overrides:</b> room selector, inherited vs
///     overridden theme &amp; six dials, per-layer Eye (show/hide) &amp; Dice (re-roll) buttons for
///     <c>Sweeps</c>, <c>Modules</c>, <c>Props</c>, <c>Lights</c>, and <c>Greenery</c>, <c>"Reset room to map style"</c>,
///     D3 mask painting brush chips (<c>Off</c>, <c>Wear</c>, <c>Moss</c>, <c>Damage</c>, <c>No decor</c>, <c>Erase</c>)
///     with Radius &amp; Strength sliders + clear masks, and an Orphaned Overrides review &amp; cleanup notice.</item>
///   <item><b>Right — Piece Inspector:</b> picked piece name, <c>"Why is this here"</c> plain-English card,
///     compatible kit Swap dropdown, Scope segmented control (<c>This one</c> / <c>Like it here</c> / <c>All</c>),
///     <c>Pin</c> toggle, <c>Remove</c> button, and <c>"Make it mine"</c> freeze button.</item>
/// </list>
/// Zero <c>_Process</c> nodes and zero raw string-keyed Godot calls (<c>XG0001</c> clean).
/// </summary>
public sealed partial class EditorDecorRefinePanel : Control
{
    public const float TopOffsetPx = 102f;
    public const float BottomMarginPx = EditorStatusBar.BaseHeight + 10f;
    public const float SideMarginPx = 10f;
    public const float LeftWidthPx = 304f;
    public const float RightWidthPx = 330f;

    private const string ScopeThisOneId = "this_one";
    private const string ScopeLikeItHereId = "like_it_here";
    private const string ScopeAllId = "all";

    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    // ---- Left Panel: Room Card + D3 Mask Brush + Orphans ----
    private readonly EditorHudPanel _roomPanel;
    private readonly ScrollContainer _roomScroll;
    private readonly VBoxContainer _roomContent;
    private readonly HBoxContainer _roomPickerRow;
    private readonly OptionButton _roomOption;
    private readonly EditorHudButton _roomFocusBtn;
    private readonly EditorHudChip _roomStatusChip;
    private readonly HBoxContainer _roomThemeRow;
    private readonly OptionButton _roomThemeOption;
    private readonly EditorHudButton _roomRerollBtn;
    private readonly RoomDialRow _roomDetailRow;
    private readonly RoomDialRow _roomWearRow;
    private readonly RoomDialRow _roomClutterRow;
    private readonly RoomDialRow _roomGreeneryRow;
    private readonly RoomDialRow _roomWarmthRow;
    private readonly RoomDialRow _roomBrightnessRow;
    private readonly Label _layersHeader;
    private readonly VBoxContainer _layersList;
    private readonly List<LayerRowView> _layerRows = new();
    private readonly EditorHudButton _resetRoomBtn;

    // D3 Mask Paint Tool Card
    private readonly PanelContainer _maskCard;
    private readonly VBoxContainer _maskCol;
    private readonly HBoxContainer _maskHeaderRow;
    private readonly Label _maskHeader;
    private readonly Label _maskCountLabel;
    private readonly HFlowContainer _maskBrushFlow;
    private readonly List<(DecorMaskBrushKind Kind, EditorHudButton Button)> _maskButtons = new();
    private readonly SimpleSliderRow _maskRadiusSlider;
    private readonly SimpleSliderRow _maskStrengthSlider;
    private readonly HBoxContainer _maskActionRow;
    private readonly EditorHudButton _clearRoomMasksBtn;
    private readonly EditorHudButton _clearAllMasksBtn;
    private readonly Label _maskHintLabel;

    // Orphaned Overrides Card
    private readonly PanelContainer _orphanCard;
    private readonly VBoxContainer _orphanCol;
    private readonly Label _orphanTitle;
    private readonly Label _orphanListLabel;
    private readonly EditorHudButton _cleanOrphansBtn;

    // ---- Right Panel: Piece Inspector ----
    private readonly EditorHudPanel _piecePanel;
    private readonly ScrollContainer _pieceScroll;
    private readonly VBoxContainer _pieceContent;
    private readonly OptionButton _pieceQuickSelectOption;
    private readonly Label _pieceEmptyLabel;
    private readonly VBoxContainer _pieceDetailBox;
    private readonly Label _pieceTitleLabel;
    private readonly Label _pieceMetaLabel;
    private readonly PanelContainer _whyCard;
    private readonly VBoxContainer _whyCol;
    private readonly Label _whyHeader;
    private readonly Label _whyReasonLabel;
    private readonly Label _whyAnchorLabel;
    private readonly Label _whyDialLabel;
    private readonly Label _whyFairLabel;
    private readonly Label _scopeHeader;
    private readonly EditorSegmentedControl _scopeControl;
    private readonly Label _swapHeader;
    private readonly OptionButton _swapOption;
    private readonly HBoxContainer _pieceActionsRow;
    private readonly EditorHudButton _pinBtn;
    private readonly EditorHudButton _removeBtn;
    private readonly EditorHudButton _makeItMineBtn;
    private readonly EditorHudButton _proceedBtn;

    // ---- Cached state ----
    private readonly List<int> _roomOptionIds = new();
    private readonly List<string> _roomThemeOptionIds = new();
    private readonly List<string> _pieceQuickIds = new();
    private readonly List<string> _swapOptionIds = new();

    private VmapDocument? _document;
    private InterpretedMap? _map;
    private DecorThemeCatalog _catalog = DecorThemeCatalog.Empty;
    private DecorThemePack? _activeTheme;
    private DecorSolution? _solution;
    private DecorWorkspaceState _state = new();

    private float _hudScale = 1f;
    private bool _interactive = true;
    private bool _syncingUi;
    private uint _builtDecorVersion = uint.MaxValue;
    private string _builtSolutionFp = "\0";
    private string _builtSelectedPieceId = "\0";
    private int _builtSelectedRoomId = int.MinValue;
    private DecorRefineScope _builtScope = (DecorRefineScope)(-1);
    private DecorMaskBrushKind _builtMaskBrush = (DecorMaskBrushKind)(-1);

    public EditorDecorRefinePanel()
    {
        Name = "EditorDecorRefinePanel";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // =========================================================================
        //  Left Docked Panel: Room Card + D3 Mask Brush + Orphans
        // =========================================================================
        _roomPanel = new EditorHudPanel
        {
            PanelId = "decor.refine.room",
            Name = "RefineRoomPanel",
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            GrowHorizontal = GrowDirection.End,
            GrowVertical = GrowDirection.Both,
        };
        _roomPanel.ConfigureHeader("Room & Mask Paint", EditorIconId.ToolPaint, collapsible: true, closable: false);
        _roomPanel.SetRaised(true);
        AddChild(_roomPanel);

        _roomScroll = new ScrollContainer
        {
            Name = "RoomScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _roomPanel.Body.AddChild(_roomScroll);

        _roomContent = new VBoxContainer
        {
            Name = "RoomContent",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _roomScroll.AddChild(_roomContent);

        _roomPickerRow = new HBoxContainer { Name = "RoomPickerRow", MouseFilter = MouseFilterEnum.Ignore };
        _roomContent.AddChild(_roomPickerRow);

        _roomOption = new OptionButton
        {
            Name = "RoomSelector",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.None,
        };
        _roomOption.ItemSelected += OnRoomDropdownSelected;
        _roomPickerRow.AddChild(_roomOption);

        _roomFocusBtn = new EditorHudButton("Focus", EditorIconId.CursorLook, compact: true, scale: _hudScale)
        {
            Name = "FocusRoomButton",
            TooltipText = "Fly camera to the selected room",
        };
        _roomFocusBtn.Pressed += OnFocusRoomPressed;
        _roomPickerRow.AddChild(_roomFocusBtn);

        _roomStatusChip = new EditorHudChip("Following map style", EditorTone.Neutral, filled: false, scale: _hudScale)
        {
            Name = "RoomOverrideChip",
            Flat = true,
        };
        _roomContent.AddChild(_roomStatusChip);

        _roomThemeRow = new HBoxContainer { Name = "RoomThemeRow", MouseFilter = MouseFilterEnum.Ignore };
        _roomContent.AddChild(_roomThemeRow);

        _roomThemeOption = new OptionButton
        {
            Name = "RoomThemeOption",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.None,
            TooltipText = "Override this room's style or inherit the map style",
        };
        _roomThemeOption.ItemSelected += OnRoomThemeSelected;
        _roomThemeRow.AddChild(_roomThemeOption);

        _roomRerollBtn = new EditorHudButton("Roll", icon: null, compact: true, scale: _hudScale)
        {
            Name = "RoomRerollButton",
            TooltipText = "Re-roll this room's deterministic decoration seed",
        };
        _roomRerollBtn.Pressed += OnRoomRerollPressed;
        _roomThemeRow.AddChild(_roomRerollBtn);

        _roomDetailRow = new RoomDialRow("Detail", 0f, 1f, 0.02f, FormatPercent,
            v => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, detail: v)),
            () => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, clearDetail: true)));
        _roomContent.AddChild(_roomDetailRow.Root);

        _roomWearRow = new RoomDialRow("Wear", 0f, 1f, 0.02f, FormatPercent,
            v => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, wear: v)),
            () => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, clearWear: true)));
        _roomContent.AddChild(_roomWearRow.Root);

        _roomClutterRow = new RoomDialRow("Clutter", 0f, 1f, 0.02f, FormatPercent,
            v => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, clutter: v)),
            () => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, clearClutter: true)));
        _roomContent.AddChild(_roomClutterRow.Root);

        _roomGreeneryRow = new RoomDialRow("Greenery", 0f, 1f, 0.02f, FormatPercent,
            v => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, greenery: v)),
            () => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, clearGreenery: true)));
        _roomContent.AddChild(_roomGreeneryRow.Root);

        _roomWarmthRow = new RoomDialRow("Warmth", -1f, 1f, 0.05f, FormatWarmth,
            v => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, lightWarmth: v)),
            () => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, clearLightWarmth: true)));
        _roomContent.AddChild(_roomWarmthRow.Root);

        _roomBrightnessRow = new RoomDialRow("Brightness", 0.25f, 2.0f, 0.05f, FormatMultiplier,
            v => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, brightness: v)),
            () => CommitRoomOp(DecorWorkspaceModel.BuildSetRoomOverrideOp(_document!, _state.SelectedRoomId, clearBrightness: true)));
        _roomContent.AddChild(_roomBrightnessRow.Root);

        _layersHeader = MakeSectionHeader("ROOM LAYERS (EYE · RE-ROLL)", EditorHudPalette.DimText);
        _roomContent.AddChild(_layersHeader);

        _layersList = new VBoxContainer { Name = "LayersList", MouseFilter = MouseFilterEnum.Ignore };
        _roomContent.AddChild(_layersList);

        for (int i = 0; i < DecorWorkspaceModel.RoomLayerKinds.Count; i++)
        {
            DecorKitRuleKind layerKind = DecorWorkspaceModel.RoomLayerKinds[i];
            var row = new LayerRowView(
                layerKind,
                _hudScale,
                onToggleVisible: nextVis =>
                {
                    if (_document is null || _state.SelectedRoomId <= 0)
                        return;
                    CommitRoomOp(DecorWorkspaceModel.BuildToggleRoomLayerVisibilityOp(_document, _state.SelectedRoomId, layerKind, nextVis));
                },
                onReroll: OnRoomRerollPressed);
            _layersList.AddChild(row.Row);
            _layerRows.Add(row);
        }

        _resetRoomBtn = new EditorHudButton("Reset room to map style", EditorIconId.ActionUndo, compact: true, scale: _hudScale)
        {
            Name = "ResetRoomButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Clear all per-room overrides and inherit map defaults",
        };
        _resetRoomBtn.Pressed += () =>
        {
            if (_document is null || _state.SelectedRoomId <= 0)
                return;
            CommitRoomOp(DecorWorkspaceModel.BuildResetRoomOverrideOp(_document, _state.SelectedRoomId));
        };
        _roomContent.AddChild(_resetRoomBtn);

        _roomContent.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });

        // ---- D3 Mask Paint Tool Card ----
        _maskCard = new PanelContainer { Name = "MaskPaintCard", MouseFilter = MouseFilterEnum.Ignore };
        _roomContent.AddChild(_maskCard);

        _maskCol = new VBoxContainer { Name = "MaskPaintCol", MouseFilter = MouseFilterEnum.Ignore };
        _maskCard.AddChild(_maskCol);

        _maskHeaderRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _maskCol.AddChild(_maskHeaderRow);

        _maskHeader = MakeSectionHeader("MASK PAINT BRUSH", EditorHudPalette.Accent);
        _maskHeader.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _maskHeaderRow.AddChild(_maskHeader);

        _maskCountLabel = new Label
        {
            Text = "0 strokes",
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _maskHeaderRow.AddChild(_maskCountLabel);

        _maskBrushFlow = new HFlowContainer { Name = "MaskBrushFlow", MouseFilter = MouseFilterEnum.Ignore };
        _maskCol.AddChild(_maskBrushFlow);

        for (int i = 0; i < DecorWorkspaceModel.AllMaskBrushes.Count; i++)
        {
            DecorMaskBrushKind kind = DecorWorkspaceModel.AllMaskBrushes[i];
            var btn = new EditorHudButton(DecorWorkspaceModel.MaskBrushLabel(kind), icon: null, compact: true, scale: _hudScale)
            {
                IsActive = kind == DecorMaskBrushKind.None,
                TooltipText = MaskBrushTooltip(kind),
            };
            btn.Pressed += () => OnMaskBrushSelected(kind);
            _maskBrushFlow.AddChild(btn);
            _maskButtons.Add((kind, btn));
        }

        _maskRadiusSlider = new SimpleSliderRow("Brush radius", DecorWorkspaceModel.MinMaskRadius, 256f, 4f,
            v => string.Create(CultureInfo.InvariantCulture, $"{v:0} u"),
            v =>
            {
                _state.MaskBrushRadius = v;
                MaskBrushChanged?.Invoke(_state.ActiveMaskBrush, _state.MaskBrushRadius, _state.MaskBrushStrength);
            });
        _maskRadiusSlider.SetValue(DecorWorkspaceModel.DefaultMaskRadius);
        _maskCol.AddChild(_maskRadiusSlider.Root);

        _maskStrengthSlider = new SimpleSliderRow("Strength", DecorWorkspaceModel.MinMaskStrength, DecorWorkspaceModel.MaxMaskStrength, 0.05f,
            FormatPercent,
            v =>
            {
                _state.MaskBrushStrength = v;
                MaskBrushChanged?.Invoke(_state.ActiveMaskBrush, _state.MaskBrushRadius, _state.MaskBrushStrength);
            });
        _maskStrengthSlider.SetValue(DecorWorkspaceModel.DefaultMaskStrength);
        _maskCol.AddChild(_maskStrengthSlider.Root);

        _maskActionRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _maskCol.AddChild(_maskActionRow);

        _clearRoomMasksBtn = new EditorHudButton("Clear room", icon: null, compact: true, scale: _hudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Clear painted masks in the selected room (1 undo step)",
        };
        _clearRoomMasksBtn.Pressed += () =>
        {
            if (_document is null || _state.SelectedRoomId <= 0)
                return;
            CommitRoomOp(DecorWorkspaceModel.BuildClearPaintedMasksOp(_document, _state.SelectedRoomId));
        };
        _maskActionRow.AddChild(_clearRoomMasksBtn);

        _clearAllMasksBtn = new EditorHudButton("Clear all masks", EditorIconId.ActionDelete, compact: true, scale: _hudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Clear all painted wear/moss/damage/no-decoration masks across the map",
        };
        _clearAllMasksBtn.Pressed += () =>
        {
            if (_document is null)
                return;
            OpSubmitted?.Invoke(DecorWorkspaceModel.BuildClearPaintedMasksOp(_document), null);
        };
        _maskActionRow.AddChild(_clearAllMasksBtn);

        _maskHintLabel = new Label
        {
            Text = "Pick a brush, then paint directly on walls or floors in 3D.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _maskCol.AddChild(_maskHintLabel);

        // ---- Orphaned Overrides Notice ----
        _orphanCard = new PanelContainer { Name = "OrphanedOverridesCard", Visible = false, MouseFilter = MouseFilterEnum.Ignore };
        _roomContent.AddChild(_orphanCard);

        _orphanCol = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _orphanCard.AddChild(_orphanCol);

        _orphanTitle = MakeSectionHeader("STALE OVERRIDES", EditorHudPalette.Warn);
        _orphanCol.AddChild(_orphanTitle);

        _orphanListLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _orphanCol.AddChild(_orphanListLabel);

        _cleanOrphansBtn = new EditorHudButton("Remove stale overrides", EditorIconId.ActionDelete, compact: true, scale: _hudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Remove all orphaned piece overrides in one undoable step",
        };
        _cleanOrphansBtn.Pressed += () =>
        {
            if (_document is null || _solution is null)
                return;
            OpSubmitted?.Invoke(DecorWorkspaceModel.BuildRemoveStaleOverridesOp(_document, _solution), null);
        };
        _orphanCol.AddChild(_cleanOrphansBtn);

        // =========================================================================
        //  Right Docked Panel: Piece Inspector ("Why is this here", Swap, Scope, Pin, Remove, Make it mine)
        // =========================================================================
        _piecePanel = new EditorHudPanel
        {
            PanelId = "decor.refine.piece",
            Name = "RefinePiecePanel",
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            GrowHorizontal = GrowDirection.Begin,
            GrowVertical = GrowDirection.Both,
        };
        _piecePanel.ConfigureHeader("Piece Inspector", EditorIconId.ToolSelect, collapsible: true, closable: false);
        _piecePanel.SetRaised(true);
        AddChild(_piecePanel);

        _pieceQuickSelectOption = new OptionButton
        {
            Name = "PieceQuickSelect",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.None,
            TooltipText = "Select any generated piece in the current room to inspect or refine",
        };
        _pieceQuickSelectOption.ItemSelected += OnQuickPieceSelected;
        _piecePanel.Body.AddChild(_pieceQuickSelectOption);

        _pieceScroll = new ScrollContainer
        {
            Name = "PieceScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _piecePanel.Body.AddChild(_pieceScroll);

        _pieceContent = new VBoxContainer
        {
            Name = "PieceContent",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _pieceScroll.AddChild(_pieceContent);

        _pieceEmptyLabel = new Label
        {
            Name = "PieceEmpty",
            Text = "Click a decoration piece in 3D or pick one from the dropdown above to inspect why it is there, swap it, pin it, remove it, or make it mine.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _pieceContent.AddChild(_pieceEmptyLabel);

        _pieceDetailBox = new VBoxContainer
        {
            Name = "PieceDetailBox",
            Visible = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _pieceContent.AddChild(_pieceDetailBox);

        _pieceTitleLabel = new Label { MouseFilter = MouseFilterEnum.Ignore };
        _pieceDetailBox.AddChild(_pieceTitleLabel);

        _pieceMetaLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _pieceDetailBox.AddChild(_pieceMetaLabel);

        // "Why is this here" card
        _whyCard = new PanelContainer { Name = "WhyIsThisHereCard", MouseFilter = MouseFilterEnum.Ignore };
        _pieceDetailBox.AddChild(_whyCard);

        _whyCol = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _whyCard.AddChild(_whyCol);

        _whyHeader = MakeSectionHeader("WHY IS THIS HERE", EditorHudPalette.Info);
        _whyCol.AddChild(_whyHeader);

        _whyReasonLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _whyCol.AddChild(_whyReasonLabel);

        _whyAnchorLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _whyCol.AddChild(_whyAnchorLabel);

        _whyDialLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _whyCol.AddChild(_whyDialLabel);

        _whyFairLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _whyCol.AddChild(_whyFairLabel);

        // Scope selector
        _scopeHeader = MakeSectionHeader("APPLY CHANGE TO", EditorHudPalette.DimText);
        _pieceDetailBox.AddChild(_scopeHeader);

        _scopeControl = new EditorSegmentedControl { Name = "ScopeControl", HudScale = _hudScale };
        _scopeControl.SelectionChanged += OnScopeSegmentChanged;
        _pieceDetailBox.AddChild(_scopeControl);

        // Swap dropdown
        _swapHeader = MakeSectionHeader("SWAP KIT PIECE", EditorHudPalette.DimText);
        _pieceDetailBox.AddChild(_swapHeader);

        _swapOption = new OptionButton
        {
            Name = "SwapKitOption",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.None,
            TooltipText = "Swap this piece (and matching pieces in scope) to another compatible kit model",
        };
        _swapOption.ItemSelected += OnSwapSelected;
        _pieceDetailBox.AddChild(_swapOption);

        // Pin + Remove
        _pieceActionsRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _pieceDetailBox.AddChild(_pieceActionsRow);

        _pinBtn = new EditorHudButton("Pin", EditorIconId.ActionSnap, keyHint: "P", compact: true, scale: _hudScale)
        {
            Name = "PinPieceButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Pin this piece so it survives seed re-rolls and style changes",
        };
        _pinBtn.Pressed += OnPinPressed;
        _pieceActionsRow.AddChild(_pinBtn);

        _removeBtn = new EditorHudButton("Remove", EditorIconId.ActionDelete, compact: true, scale: _hudScale)
        {
            Name = "RemovePieceButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Remove piece(s) matching the active scope in one undoable step",
        };
        _removeBtn.Pressed += OnRemovePressed;
        _pieceActionsRow.AddChild(_removeBtn);

        // Make it mine freeze CTA
        _makeItMineBtn = new EditorHudButton("Make it mine (freeze to brushes)", EditorIconId.ToolBrush, compact: false, scale: _hudScale)
        {
            Name = "MakeItMineButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Convert this piece into ordinary editable map brushes (and a light entity if lit) in 1 undo step",
        };
        _makeItMineBtn.Pressed += OnMakeItMinePressed;
        _pieceDetailBox.AddChild(_makeItMineBtn);

        _proceedBtn = new EditorHudButton("Finish & compare ›", icon: null, compact: false, scale: _hudScale)
        {
            Name = "ProceedToFinishButton",
            Role = EditorButtonRole.Primary,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Advance to Step 4 — Finish, compare before/after, and playtest",
        };
        _proceedBtn.Pressed += () => ProceedToFinishRequested?.Invoke();
        _piecePanel.Body.AddChild(_proceedBtn);

        ApplyHudScale(1f);
    }

    // =============================================================================================
    //  Public Events & Properties
    // =============================================================================================

    /// <summary>Emitted with <c>(op, roomScopeHint)</c>. Non-null <c>roomScopeHint</c> triggers fast per-room solve.</summary>
    public event Action<IVmapOp, int?>? OpSubmitted;
    public event Action<string?>? PieceSelected;
    public event Action<int>? RoomSelected;
    public event Action<NVec3, NVec3>? FlyToRequested;
    public event Action<DecorMaskBrushKind, float, float>? MaskBrushChanged;
    public event Action? ProceedToFinishRequested;

    public bool HasTextInputFocus => false;

    public bool ContainsPoint(Vector2 screenPos)
        => Visible && (_roomPanel.ContainsPoint(screenPos) || _piecePanel.ContainsPoint(screenPos));

    public void SetInteractive(bool interactive)
    {
        _interactive = interactive;
        _roomPanel.SetInteractive(interactive);
        _piecePanel.SetInteractive(interactive);
    }

    public void ApplyHudScale(float scale)
    {
        _hudScale = EditorHudStyle.ClampScale(scale);
        _roomPanel.ApplyHudScale(_hudScale);
        _piecePanel.ApplyHudScale(_hudScale);
        ApplyChrome();
    }

    public void RefreshChrome()
    {
        _roomPanel.RefreshChrome();
        _piecePanel.RefreshChrome();
        ApplyChrome();
    }

    /// <summary>Change-gated sync from <see cref="EditorDecorateWorkspace"/>.</summary>
    public void Sync(
        VmapDocument? doc,
        InterpretedMap? map,
        DecorThemeCatalog catalog,
        DecorThemePack? activeTheme,
        DecorSolution? solution,
        DecorWorkspaceState state,
        bool visible)
    {
        if (Visible != visible)
            Visible = visible;
        if (!visible)
            return;

        _document = doc;
        _map = map;
        _catalog = catalog ?? DecorThemeCatalog.Empty;
        _activeTheme = activeTheme;
        _solution = solution;
        _state = state;

        // Ensure a valid selected room if any active rooms exist.
        if (_map is not null && (_state.SelectedRoomId <= 0 || _map.FindRoom(_state.SelectedRoomId) is null))
        {
            for (int i = 0; i < _map.Rooms.Count; i++)
            {
                if (!_map.Rooms[i].Ignored)
                {
                    _state.SelectedRoomId = _map.Rooms[i].Id;
                    break;
                }
            }
        }

        uint decorVer = doc?.Decor.DecorVersion ?? 0u;
        string solFp = solution?.SolutionFingerprint ?? string.Empty;
        string selPiece = _state.SelectedPieceId ?? string.Empty;

        bool changed = decorVer != _builtDecorVersion
            || !string.Equals(solFp, _builtSolutionFp, StringComparison.Ordinal)
            || !string.Equals(selPiece, _builtSelectedPieceId, StringComparison.OrdinalIgnoreCase)
            || _state.SelectedRoomId != _builtSelectedRoomId
            || _state.RefineScope != _builtScope
            || _state.ActiveMaskBrush != _builtMaskBrush;

        if (!changed)
            return;

        _syncingUi = true;
        try
        {
            RefreshRoomCard();
            RefreshMaskCard();
            RefreshOrphanCard();
            RefreshPieceInspector();
        }
        finally
        {
            _syncingUi = false;
        }

        _builtDecorVersion = decorVer;
        _builtSolutionFp = solFp;
        _builtSelectedPieceId = selPiece;
        _builtSelectedRoomId = _state.SelectedRoomId;
        _builtScope = _state.RefineScope;
        _builtMaskBrush = _state.ActiveMaskBrush;
        SetInteractive(_interactive);
    }

    // =============================================================================================
    //  Room Card Refresh & Handlers
    // =============================================================================================

    private void RefreshRoomCard()
    {
        _roomOption.Clear();
        _roomOptionIds.Clear();

        int selectedRoomIdx = -1;
        if (_map is not null)
        {
            for (int i = 0; i < _map.Rooms.Count; i++)
            {
                InterpretedRoom r = _map.Rooms[i];
                if (r.Ignored)
                    continue;
                string label = string.IsNullOrWhiteSpace(r.Name)
                    ? string.Create(CultureInfo.InvariantCulture, $"Room {r.Id} ({r.Role})")
                    : $"{r.Name} ({r.Role})";
                _roomOption.AddItem(label);
                _roomOptionIds.Add(r.Id);
                if (r.Id == _state.SelectedRoomId)
                    selectedRoomIdx = _roomOptionIds.Count - 1;
            }
        }

        if (_roomOptionIds.Count == 0)
        {
            _roomOption.AddItem("(No rooms)");
            _roomOption.Select(0);
            _roomFocusBtn.Disabled = true;
            _roomRerollBtn.Disabled = true;
            _resetRoomBtn.Disabled = true;
            _roomStatusChip.SetText("No active room");
            _roomStatusChip.SetTone(EditorTone.Neutral, filled: false);
            return;
        }

        if (selectedRoomIdx < 0)
        {
            selectedRoomIdx = 0;
            _state.SelectedRoomId = _roomOptionIds[0];
        }
        _roomOption.Select(selectedRoomIdx);
        _roomFocusBtn.Disabled = false;
        _roomRerollBtn.Disabled = false;

        InterpretedRoom? room = _map?.FindRoom(_state.SelectedRoomId);
        if (room is null || _document is null)
            return;

        DecorRoomCardModel card = DecorWorkspaceModel.BuildRoomCardModel(_document, room, _solution);
        _roomStatusChip.SetText(card.HasAnyOverride
            ? string.Create(CultureInfo.InvariantCulture, $"Room override active · {card.TotalPieceCount} pcs")
            : string.Create(CultureInfo.InvariantCulture, $"Following map style · {card.TotalPieceCount} pcs"));
        _roomStatusChip.SetTone(card.HasAnyOverride ? EditorTone.Accent : EditorTone.Neutral, filled: card.HasAnyOverride);
        _resetRoomBtn.Disabled = !card.HasAnyOverride;

        // Room theme override dropdown
        _roomThemeOption.Clear();
        _roomThemeOptionIds.Clear();
        _roomThemeOption.AddItem("(Inherit map style)");
        _roomThemeOptionIds.Add(string.Empty);
        int selectedThemeIdx = 0;
        for (int i = 0; i < _catalog.Packs.Count; i++)
        {
            DecorThemePack p = _catalog.Packs[i];
            _roomThemeOption.AddItem(p.DisplayName);
            _roomThemeOptionIds.Add(p.Id);
            if (!string.IsNullOrWhiteSpace(card.ThemeIdOverride)
                && string.Equals(p.Id, card.ThemeIdOverride, StringComparison.OrdinalIgnoreCase))
            {
                selectedThemeIdx = i + 1;
            }
        }
        _roomThemeOption.Select(selectedThemeIdx);

        _roomRerollBtn.SetLabel(string.Create(CultureInfo.InvariantCulture, $"Roll #{card.EffectiveSeed}"));

        _roomDetailRow.Sync(card.EffectiveDetail, card.DetailOverridden);
        _roomWearRow.Sync(card.EffectiveWear, card.WearOverridden);
        _roomClutterRow.Sync(card.EffectiveClutter, card.ClutterOverridden);
        _roomGreeneryRow.Sync(card.EffectiveGreenery, card.GreeneryOverridden);
        _roomWarmthRow.Sync(card.EffectiveLightWarmth, card.LightWarmthOverridden);
        _roomBrightnessRow.Sync(card.EffectiveBrightness, card.BrightnessOverridden);

        for (int i = 0; i < _layerRows.Count && i < card.Layers.Count; i++)
            _layerRows[i].Sync(card.Layers[i]);
    }

    private void RefreshMaskCard()
    {
        int totalStrokes = _document?.Decor.Recipe.PaintedMasks.Count ?? 0;
        _maskCountLabel.Text = totalStrokes == 1
            ? "1 stroke"
            : string.Create(CultureInfo.InvariantCulture, $"{totalStrokes} strokes");

        for (int i = 0; i < _maskButtons.Count; i++)
            _maskButtons[i].Button.IsActive = _maskButtons[i].Kind == _state.ActiveMaskBrush;

        _maskRadiusSlider.SetValue(_state.MaskBrushRadius);
        _maskStrengthSlider.SetValue(_state.MaskBrushStrength);
        _clearAllMasksBtn.Disabled = totalStrokes == 0;
        _clearRoomMasksBtn.Disabled = totalStrokes == 0 || _state.SelectedRoomId <= 0;
    }

    private void RefreshOrphanCard()
    {
        IReadOnlyList<DecorOrphanedOverride> orphans = DecorWorkspaceModel.GetOrphanedOverrides(_solution);
        _orphanCard.Visible = orphans.Count > 0;
        if (orphans.Count == 0)
            return;

        _orphanTitle.Text = string.Create(CultureInfo.InvariantCulture, $"STALE OVERRIDES ({orphans.Count})");
        int previewCount = Math.Min(orphans.Count, 3);
        var lines = new string[previewCount + (orphans.Count > previewCount ? 1 : 0)];
        for (int i = 0; i < previewCount; i++)
            lines[i] = $"• {orphans[i].PieceId}";
        if (orphans.Count > previewCount)
            lines[previewCount] = string.Create(CultureInfo.InvariantCulture, $"…and {orphans.Count - previewCount} more");
        _orphanListLabel.Text = string.Join('\n', lines);
    }

    private void RefreshPieceInspector()
    {
        _pieceQuickSelectOption.Clear();
        _pieceQuickIds.Clear();
        _pieceQuickSelectOption.AddItem("(Pick a piece in this room…)");
        _pieceQuickIds.Add(string.Empty);

        int selQuickIdx = 0;
        if (_solution is not null)
        {
            for (int i = 0; i < _solution.Pieces.Count; i++)
            {
                DecorSolvedPiece p = _solution.Pieces[i];
                if (_state.SelectedRoomId > 0 && p.RoomId != _state.SelectedRoomId)
                    continue;
                string pinTag = p.IsPinned ? " [Pinned]" : string.Empty;
                _pieceQuickSelectOption.AddItem($"{DecorWorkspaceModel.FormatKitIdDisplayName(p.ProfileOrModuleId)} · {p.TargetClass}{pinTag}");
                _pieceQuickIds.Add(p.PieceId);
                if (string.Equals(p.PieceId, _state.SelectedPieceId, StringComparison.OrdinalIgnoreCase))
                    selQuickIdx = _pieceQuickIds.Count - 1;
            }
        }
        _pieceQuickSelectOption.Select(selQuickIdx);

        DecorSolvedPiece? piece = DecorWorkspaceModel.FindPieceById(_solution, _state.SelectedPieceId);
        _pieceEmptyLabel.Visible = piece is null;
        _pieceDetailBox.Visible = piece is not null;

        if (piece is null)
            return;

        DecorPieceExplanation info = DecorWorkspaceModel.BuildPieceExplanation(piece, _activeTheme, _map, _solution);
        _pieceTitleLabel.Text = info.DisplayName;
        _pieceMetaLabel.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"{info.LayerKind} · {info.MaterialRole} · Rule '{info.RuleId}'{(info.IsPinned ? " · Pinned" : "")}{(info.IsUserSwapped ? " · Swapped" : "")}");

        _whyReasonLabel.Text = info.PlainReason;
        _whyAnchorLabel.Text = $"Anchor: {info.AnchorSummary}";
        _whyDialLabel.Text = info.DialSummary;
        _whyFairLabel.Text = info.FairnessStatement;

        _scopeControl.SetItems(new[]
        {
            new EditorSegmentItem(ScopeThisOneId, "This one", Tooltip: "Apply swap or removal to only this piece"),
            new EditorSegmentItem(ScopeLikeItHereId, string.Create(CultureInfo.InvariantCulture, $"Like it here ({info.ScopeLikeItHereCount})"),
                Tooltip: "Apply to every piece from the same rule in this room"),
            new EditorSegmentItem(ScopeAllId, string.Create(CultureInfo.InvariantCulture, $"All ({info.ScopeAllCount})"),
                Tooltip: "Apply to every piece from the same rule across the whole map"),
        });
        _scopeControl.Select(ScopeToId(_state.RefineScope), notify: false);

        _swapOption.Clear();
        _swapOptionIds.Clear();
        int currentSwapIdx = 0;
        for (int i = 0; i < info.CompatibleSwapIds.Count; i++)
        {
            string kid = info.CompatibleSwapIds[i];
            _swapOption.AddItem(DecorWorkspaceModel.FormatKitIdDisplayName(kid));
            _swapOptionIds.Add(kid);
            if (string.Equals(kid, info.ProfileOrModuleId, StringComparison.OrdinalIgnoreCase))
                currentSwapIdx = i;
        }
        if (_swapOptionIds.Count > 0)
            _swapOption.Select(currentSwapIdx);

        _pinBtn.IsActive = info.IsPinned;
        _pinBtn.SetLabel(info.IsPinned ? "Pinned" : "Pin");
    }

    // =============================================================================================
    //  Event Handlers
    // =============================================================================================

    private void OnRoomDropdownSelected(long index)
    {
        if (_syncingUi || index < 0 || index >= _roomOptionIds.Count)
            return;
        int roomId = _roomOptionIds[(int)index];
        _state.SelectedRoomId = roomId;
        RoomSelected?.Invoke(roomId);
        _builtSelectedRoomId = int.MinValue;
        Sync(_document, _map, _catalog, _activeTheme, _solution, _state, Visible);
    }

    private void OnFocusRoomPressed()
    {
        InterpretedRoom? room = _map?.FindRoom(_state.SelectedRoomId);
        if (room is null)
            return;
        NVec3 focus = room.Center + new NVec3(0f, -MathF.Max(112f, room.Size.Y * 0.35f), MathF.Max(56f, room.Size.Z * 0.25f));
        FlyToRequested?.Invoke(focus, room.Center);
    }

    private void OnRoomThemeSelected(long index)
    {
        if (_syncingUi || _document is null || _state.SelectedRoomId <= 0 || index < 0 || index >= _roomThemeOptionIds.Count)
            return;
        string chosen = _roomThemeOptionIds[(int)index];
        SetDecorStateOp op = string.IsNullOrEmpty(chosen)
            ? DecorWorkspaceModel.BuildSetRoomOverrideOp(_document, _state.SelectedRoomId, clearTheme: true, clearVariant: true)
            : DecorWorkspaceModel.BuildSetRoomOverrideOp(_document, _state.SelectedRoomId, themeId: chosen, clearVariant: true);
        CommitRoomOp(op);
    }

    private void OnRoomRerollPressed()
    {
        if (_document is null || _state.SelectedRoomId <= 0)
            return;
        CommitRoomOp(DecorWorkspaceModel.BuildRerollRoomSeedOp(_document, _state.SelectedRoomId));
    }

    private void OnMaskBrushSelected(DecorMaskBrushKind kind)
    {
        _state.ActiveMaskBrush = kind;
        RefreshMaskCard();
        MaskBrushChanged?.Invoke(_state.ActiveMaskBrush, _state.MaskBrushRadius, _state.MaskBrushStrength);
    }

    private void OnQuickPieceSelected(long index)
    {
        if (_syncingUi || index < 0 || index >= _pieceQuickIds.Count)
            return;
        string pid = _pieceQuickIds[(int)index];
        _state.SelectedPieceId = string.IsNullOrEmpty(pid) ? null : pid;
        PieceSelected?.Invoke(_state.SelectedPieceId);
        _builtSelectedPieceId = "\0";
        Sync(_document, _map, _catalog, _activeTheme, _solution, _state, Visible);
    }

    private void OnScopeSegmentChanged(string id)
    {
        _state.RefineScope = id switch
        {
            ScopeLikeItHereId => DecorRefineScope.LikeItHere,
            ScopeAllId => DecorRefineScope.All,
            _ => DecorRefineScope.ThisOne,
        };
    }

    private void OnSwapSelected(long index)
    {
        if (_syncingUi || _document is null || _solution is null || string.IsNullOrWhiteSpace(_state.SelectedPieceId))
            return;
        if (index < 0 || index >= _swapOptionIds.Count)
            return;

        string targetKitId = _swapOptionIds[(int)index];
        int? roomHint = _state.RefineScope == DecorRefineScope.All
            ? null
            : DecorWorkspaceModel.FindPieceById(_solution, _state.SelectedPieceId)?.RoomId;
        SetDecorStateOp op = DecorWorkspaceModel.BuildSwapPieceOp(_document, _solution, _state.SelectedPieceId, targetKitId, _state.RefineScope);
        OpSubmitted?.Invoke(op, roomHint);
    }

    private void OnPinPressed()
    {
        if (_document is null || string.IsNullOrWhiteSpace(_state.SelectedPieceId))
            return;
        DecorSolvedPiece? piece = DecorWorkspaceModel.FindPieceById(_solution, _state.SelectedPieceId);
        bool nextPinned = !(piece?.IsPinned ?? false);
        OpSubmitted?.Invoke(DecorWorkspaceModel.BuildPinPieceOp(_document, _state.SelectedPieceId, nextPinned), piece?.RoomId);
    }

    private void OnRemovePressed()
    {
        if (_document is null || _solution is null || string.IsNullOrWhiteSpace(_state.SelectedPieceId))
            return;
        int? roomHint = _state.RefineScope == DecorRefineScope.All
            ? null
            : DecorWorkspaceModel.FindPieceById(_solution, _state.SelectedPieceId)?.RoomId;
        SetDecorStateOp op = DecorWorkspaceModel.BuildRemovePieceOp(_document, _solution, _state.SelectedPieceId, _state.RefineScope);
        _state.SelectedPieceId = null;
        OpSubmitted?.Invoke(op, roomHint);
    }

    private void OnMakeItMinePressed()
    {
        if (_document is null || string.IsNullOrWhiteSpace(_state.SelectedPieceId))
            return;
        DecorSolvedPiece? piece = DecorWorkspaceModel.FindPieceById(_solution, _state.SelectedPieceId);
        if (piece is null)
            return;
        FreezeDecorPieceOp op = DecorWorkspaceModel.BuildMakeItMineOp(_document, piece);
        _state.SelectedPieceId = null;
        OpSubmitted?.Invoke(op, piece.RoomId);
    }

    private void CommitRoomOp(SetDecorStateOp op)
    {
        if (_syncingUi || _document is null)
            return;
        OpSubmitted?.Invoke(op, _state.SelectedRoomId > 0 ? _state.SelectedRoomId : null);
    }

    // =============================================================================================
    //  Chrome & Styling
    // =============================================================================================

    private void ApplyChrome()
    {
        float s = _hudScale;
        float top = EditorHudStyle.Px(TopOffsetPx, s);
        float bottom = EditorHudStyle.Px(BottomMarginPx, s);
        float margin = EditorHudStyle.Px(SideMarginPx, s);
        float lw = EditorHudStyle.Px(LeftWidthPx, s);
        float rw = EditorHudStyle.Px(RightWidthPx, s);

        _roomPanel.OffsetLeft = margin;
        _roomPanel.OffsetRight = margin + lw;
        _roomPanel.OffsetTop = top;
        _roomPanel.OffsetBottom = -bottom;
        _roomPanel.CustomMinimumSize = new Vector2(lw, 0f);

        _piecePanel.OffsetRight = -margin;
        _piecePanel.OffsetLeft = -(margin + rw);
        _piecePanel.OffsetTop = top;
        _piecePanel.OffsetBottom = -bottom;
        _piecePanel.CustomMinimumSize = new Vector2(rw, 0f);

        int sep = EditorHudStyle.Px(5, s);
        _roomContent.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _roomPickerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _roomThemeRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _layersList.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, s));
        _maskCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _maskBrushFlow.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(4, s));
        _maskBrushFlow.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, s));
        _maskActionRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _orphanCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _pieceContent.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _pieceDetailBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _whyCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, s));
        _pieceActionsRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));

        _maskCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: true, padH: 7f, padV: 6f));

        StyleBoxFlat orphanBox = EditorHudStyle.MakePanelBox(s, raised: true, padH: 7f, padV: 6f);
        orphanBox.BorderColor = EditorHudPalette.Warn;
        orphanBox.BorderWidthLeft = EditorHudStyle.Px(3, s);
        _orphanCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, orphanBox);

        StyleBoxFlat whyBox = EditorHudStyle.MakePanelBox(s, raised: true, padH: 8f, padV: 6f);
        whyBox.BorderColor = EditorHudPalette.Info;
        whyBox.BorderWidthLeft = EditorHudStyle.Px(3, s);
        _whyCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, whyBox);

        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s);
        int capPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        int keyPx = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s);

        ApplySectionFont(_layersHeader, s);
        ApplySectionFont(_maskHeader, s);
        ApplySectionFont(_orphanTitle, s);
        ApplySectionFont(_whyHeader, s);
        ApplySectionFont(_scopeHeader, s);
        ApplySectionFont(_swapHeader, s);

        _maskCountLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _maskCountLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _maskHintLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _maskHintLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
        _orphanListLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _orphanListLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);

        _pieceEmptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, capPx);
        _pieceEmptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _pieceTitleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseHeaderFontSize, s));
        _pieceTitleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _pieceTitleLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _pieceMetaLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _pieceMetaLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _whyReasonLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, bodyPx);
        _whyReasonLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        _whyAnchorLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _whyAnchorLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _whyDialLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _whyDialLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
        _whyFairLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _whyFairLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Good);

        _roomFocusBtn.HudScale = s;
        _roomStatusChip.HudScale = s;
        _roomRerollBtn.HudScale = s;
        _resetRoomBtn.HudScale = s;
        _clearRoomMasksBtn.HudScale = s;
        _clearAllMasksBtn.HudScale = s;
        _cleanOrphansBtn.HudScale = s;
        _scopeControl.HudScale = s;
        _pinBtn.HudScale = s;
        _removeBtn.HudScale = s;
        _makeItMineBtn.HudScale = s;
        _proceedBtn.HudScale = s;

        _roomDetailRow.ApplyScale(s);
        _roomWearRow.ApplyScale(s);
        _roomClutterRow.ApplyScale(s);
        _roomGreeneryRow.ApplyScale(s);
        _roomWarmthRow.ApplyScale(s);
        _roomBrightnessRow.ApplyScale(s);
        _maskRadiusSlider.ApplyScale(s);
        _maskStrengthSlider.ApplyScale(s);

        for (int i = 0; i < _layerRows.Count; i++)
            _layerRows[i].ApplyScale(s);
        for (int i = 0; i < _maskButtons.Count; i++)
            _maskButtons[i].Button.HudScale = s;
    }

    private static string ScopeToId(DecorRefineScope scope) => scope switch
    {
        DecorRefineScope.LikeItHere => ScopeLikeItHereId,
        DecorRefineScope.All => ScopeAllId,
        _ => ScopeThisOneId,
    };

    private static string MaskBrushTooltip(DecorMaskBrushKind kind) => kind switch
    {
        DecorMaskBrushKind.None => "Turn mask painting off (return to piece picking)",
        DecorMaskBrushKind.Wear => "Paint additional surface scuffing, rust, and traffic wear",
        DecorMaskBrushKind.Moss => "Paint moss and creeping greenery density",
        DecorMaskBrushKind.Damage => "Paint scorched/damaged weathering patches",
        DecorMaskBrushKind.NoDecoration => "Mark an area as off-limits so procedural pieces leave it clear",
        DecorMaskBrushKind.Erase => "Erase painted masks or clear procedural wear/moss in the brush radius",
        _ => string.Empty,
    };

    private static Label MakeSectionHeader(string text, Color color)
    {
        var lbl = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        return lbl;
    }

    private static void ApplySectionFont(Label lbl, float scale)
    {
        lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, scale));
        if (EditorHudStyle.BoldFont is { } bold)
            lbl.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
    }

    private static string FormatPercent(float v) => string.Create(CultureInfo.InvariantCulture, $"{MathF.Round(v * 100f):0}%");
    private static string FormatWarmth(float v) => string.Create(CultureInfo.InvariantCulture, $"{(v >= 0f ? "+" : "")}{MathF.Round(v * 100f):0}");
    private static string FormatMultiplier(float v) => string.Create(CultureInfo.InvariantCulture, $"{v:0.00}×");

    // =============================================================================================
    //  Nested Helper Rows (Zero _Process, Zero XG0001)
    // =============================================================================================

    private sealed class RoomDialRow
    {
        private readonly Label _title;
        private readonly Label _value;
        private readonly EditorHudButton _resetBtn;
        private readonly HSlider _slider;
        private readonly Func<float, string> _formatter;
        private bool _suppress;

        public RoomDialRow(
            string title,
            float min,
            float max,
            float step,
            Func<float, string> formatter,
            Action<float> onChanged,
            Action onReset)
        {
            _formatter = formatter;
            // Single-line horizontal slider matching Mockup 09's compact room dial rows.
            Root = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };

            _title = new Label { Text = title, VerticalAlignment = VerticalAlignment.Center, MouseFilter = MouseFilterEnum.Ignore };
            Root.AddChild(_title);

            _value = new Label { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, MouseFilter = MouseFilterEnum.Ignore };

            _slider = new HSlider
            {
                MinValue = min,
                MaxValue = max,
                Step = step,
                FocusMode = FocusModeEnum.None,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };
            _slider.ValueChanged += v =>
            {
                float fv = (float)v;
                _value.Text = _formatter(fv);
                if (!_suppress)
                    onChanged(fv);
            };
            Root.AddChild(_slider);
            Root.AddChild(_value);

            _resetBtn = new EditorHudButton("↺", icon: null, compact: true)
            {
                Role = EditorButtonRole.Flat,
                Visible = false,
                TooltipText = $"Reset room '{title}' back to map default",
            };
            _resetBtn.Pressed += onReset;
            Root.AddChild(_resetBtn);
        }

        public HBoxContainer Root { get; }

        public void Sync(float value, bool overridden)
        {
            _suppress = true;
            _slider.Value = Math.Clamp(value, (float)_slider.MinValue, (float)_slider.MaxValue);
            _value.Text = _formatter((float)_slider.Value);
            _resetBtn.Visible = overridden;
            _title.AddThemeColorOverride(EditorHudStyle.PropFontColor, overridden ? EditorHudPalette.Bright : EditorHudPalette.DimText);
            _value.AddThemeColorOverride(EditorHudStyle.PropFontColor, overridden ? EditorHudPalette.Accent : EditorHudPalette.DimText);
            _suppress = false;
        }

        public void ApplyScale(float scale)
        {
            Root.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, scale));
            int px = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, scale);
            int valPx = EditorHudStyle.Px(11.5f, scale);
            _title.CustomMinimumSize = new Vector2(EditorHudStyle.Px(76, scale), 0f);
            _title.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _value.CustomMinimumSize = new Vector2(EditorHudStyle.Px(38, scale), 0f);
            _value.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, valPx);
            if (EditorHudStyle.MonoFont is { } mono)
                _value.AddThemeFontOverride(EditorHudStyle.PropFont, mono);
            _resetBtn.HudScale = scale;
        }
    }

    private sealed class LayerRowView
    {
        private readonly Label _nameLabel;
        private readonly Label _countLabel;
        private readonly EditorHudButton _eyeBtn;
        private readonly EditorHudButton _diceBtn;
        private bool _visible = true;

        public LayerRowView(DecorKitRuleKind kind, float scale, Action<bool> onToggleVisible, Action onReroll)
        {
            Row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };

            // Mockup 09 .lay row: [eye icon] [Layer name] [mono count] [reroll button]
            _eyeBtn = new EditorHudButton(label: null, EditorIconId.ActionShowAll, compact: true, scale: scale)
            {
                Role = EditorButtonRole.Flat,
                TooltipText = $"Toggle {DecorWorkspaceModel.LayerDisplayName(kind)} visibility in this room",
            };
            _eyeBtn.Pressed += () => onToggleVisible(!_visible);
            Row.AddChild(_eyeBtn);

            _nameLabel = new Label
            {
                Text = DecorWorkspaceModel.LayerDisplayName(kind),
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            Row.AddChild(_nameLabel);

            _countLabel = new Label
            {
                Text = "0",
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            Row.AddChild(_countLabel);

            _diceBtn = new EditorHudButton("↻", icon: null, compact: true, scale: scale)
            {
                Role = EditorButtonRole.Flat,
                TooltipText = $"Re-roll room seed to vary {DecorWorkspaceModel.LayerDisplayName(kind)}",
            };
            _diceBtn.Pressed += onReroll;
            Row.AddChild(_diceBtn);

            ApplyScale(scale);
        }

        public HBoxContainer Row { get; }

        public void Sync(DecorRoomLayerInfo info)
        {
            _visible = info.Visible;
            _countLabel.Text = info.PieceCount.ToString(CultureInfo.InvariantCulture);
            _eyeBtn.SetIcon(info.Visible ? EditorIconId.ActionShowAll : EditorIconId.ActionHide);
            _eyeBtn.IsActive = false;
            _nameLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, info.Visible ? EditorHudPalette.Text : EditorHudPalette.FaintText);
        }

        public void ApplyScale(float scale)
        {
            Row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, scale));
            int px = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, scale);
            _nameLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _countLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11, scale));
            _countLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            if (EditorHudStyle.MonoFont is { } mono)
                _countLabel.AddThemeFontOverride(EditorHudStyle.PropFont, mono);
            _eyeBtn.HudScale = scale;
            _diceBtn.HudScale = scale;
        }
    }

    private sealed class SimpleSliderRow
    {
        private readonly Label _title;
        private readonly Label _value;
        private readonly HSlider _slider;
        private readonly Func<float, string> _formatter;
        private bool _suppress;

        public SimpleSliderRow(string title, float min, float max, float step, Func<float, string> formatter, Action<float> onChanged)
        {
            _formatter = formatter;
            Root = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };

            var top = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            Root.AddChild(top);

            _title = new Label { Text = title, SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            top.AddChild(_title);

            _value = new Label { HorizontalAlignment = HorizontalAlignment.Right, MouseFilter = MouseFilterEnum.Ignore };
            top.AddChild(_value);

            _slider = new HSlider
            {
                MinValue = min,
                MaxValue = max,
                Step = step,
                FocusMode = FocusModeEnum.None,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
            };
            _slider.ValueChanged += v =>
            {
                float fv = (float)v;
                _value.Text = _formatter(fv);
                if (!_suppress)
                    onChanged(fv);
            };
            Root.AddChild(_slider);
        }

        public VBoxContainer Root { get; }

        public void SetValue(float value)
        {
            _suppress = true;
            _slider.Value = Math.Clamp(value, (float)_slider.MinValue, (float)_slider.MaxValue);
            _value.Text = _formatter((float)_slider.Value);
            _suppress = false;
        }

        public void ApplyScale(float scale)
        {
            Root.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(1, scale));
            int px = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, scale);
            _title.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _title.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
            _value.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _value.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        }
    }
}
