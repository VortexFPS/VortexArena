using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Right-docked collapsible Inspector panel for the active map-editor selection (backlog H4, overhaul plan §5,
/// mockup 1).
///
/// Auto-hides cleanly when nothing is selected (plan §14) and collapses to a slim header bar via the built-in
/// <see cref="EditorHudPanel"/> chevron toggle. Exposes typed Position (X/Y/Z), Size (W/D/H), Turn (-90°/+90°
/// and typed yaw), Material (shortened name + Pick/Browse), Structural/Detail toggle, Group display + inline
/// assignment, and a 2×3 quick-action grid (Duplicate, Turn 90°, Hide, Isolate, Focus, Delete).
///
/// Every typed edit builds an undoable <see cref="IVmapOp"/> via <see cref="EditorInspectorModel"/> and commits
/// it through <see cref="ApplyOpSink"/>. Active <see cref="LineEdit"/> fields are guarded by <c>HasFocus()</c>
/// so live frame sync never overwrites user input mid-edit. Zero per-frame <c>_Process</c> overhead.
/// </summary>
public sealed partial class EditorInspectorPanel : EditorHudPanel
{
    public const float BaseWidthPx = 256f;
    public const float TopOffsetPx = 104f;
    public const float RightMarginPx = 10f;

    private const string SegStructural = "structural";
    private const string SegDetail = "detail";

    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    private readonly bool _initialized;

    // ---- Title + kind badge ----
    private readonly HBoxContainer _titleRow;
    private readonly EditorIconRect _selectionIcon;
    private readonly Label _selectionTitleLabel;
    private readonly EditorHudChip _kindBadge;

    // ---- Transform rows (Position, Size, Turn) ----
    private readonly Label _posCaption;
    private readonly HBoxContainer _posRow;
    private readonly Label _posXTag;
    private readonly Label _posYTag;
    private readonly Label _posZTag;
    private readonly LineEdit _posX;
    private readonly LineEdit _posY;
    private readonly LineEdit _posZ;

    private readonly Label _sizeCaption;
    private readonly HBoxContainer _sizeRow;
    private readonly Label _sizeWTag;
    private readonly Label _sizeDTag;
    private readonly Label _sizeHTag;
    private readonly LineEdit _sizeW;
    private readonly LineEdit _sizeD;
    private readonly LineEdit _sizeH;

    private readonly HBoxContainer _turnRow;
    private readonly Label _turnCaption;
    private readonly EditorHudButton _turnMinus90Btn;
    private readonly EditorHudButton _turnPlus90Btn;
    private readonly LineEdit _turnYaw;

    // ---- Material section ----
    private readonly HSeparator _propsSeparator;
    private readonly VBoxContainer _materialSection;
    private readonly HBoxContainer _materialHeaderRow;
    private readonly Label _materialCaption;
    private readonly Label _materialNameLabel;
    private readonly HBoxContainer _materialButtonsRow;
    private readonly EditorHudButton _pickShaderBtn;
    private readonly EditorHudButton _browseShaderBtn;

    // ---- Kind (Structural / Detail) ----
    private readonly HBoxContainer _kindSection;
    private readonly Label _kindCaption;
    private readonly EditorSegmentedControl _kindSegment;

    // ---- Group ----
    private readonly VBoxContainer _groupSection;
    private readonly HBoxContainer _groupRow;
    private readonly Label _groupCaption;
    private readonly Label _groupNameLabel;
    private readonly EditorHudButton _groupEditBtn;
    private readonly HBoxContainer _groupEditRow;
    private readonly LineEdit _groupInput;
    private readonly EditorHudButton _groupApplyBtn;
    private readonly EditorHudButton _groupClearBtn;

    // ---- Quick actions (2x3 grid) ----
    private readonly HSeparator _actionsSeparator;
    private readonly GridContainer _actionsGrid;
    private readonly EditorHudButton _duplicateBtn;
    private readonly EditorHudButton _turn90Btn;
    private readonly EditorHudButton _hideBtn;
    private readonly EditorHudButton _isolateBtn;
    private readonly EditorHudButton _focusBtn;
    private readonly EditorHudButton _deleteBtn;

    // ---- Live state ----
    private EditorInspectorSnapshot _lastSnapshot = EditorInspectorSnapshot.Empty;
    private bool _hasSnapshot;
    private VmapDocument? _doc;
    private IReadOnlyList<VmapSelection>? _selection;
    private EntityDefs? _defs;
    private bool _textureLock = true;

    public EditorInspectorPanel() : this(null, null, null)
    {
    }

    public EditorInspectorPanel(
        Action<string>? executeCommand,
        Func<IVmapOp, bool>? applyOp,
        Action? focusSelection)
    {
        CommandSink = executeCommand;
        ApplyOpSink = applyOp;
        FocusSelectionCallback = focusSelection;

        PanelId = "editor.inspector";
        Name = "EditorInspectorPanel";
        Visible = false;

        AnchorLeft = 1f;
        AnchorRight = 1f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        GrowHorizontal = GrowDirection.Begin;
        GrowVertical = GrowDirection.End;

        ConfigureHeader("Inspector", EditorIconId.ToolSelect, collapsible: true, closable: false);
        CollapsedChanged += OnCollapsedChanged;

        // ---- Selection title + kind badge ----
        _titleRow = new HBoxContainer { Name = "TitleRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_titleRow);

        _selectionIcon = new EditorIconRect(EditorIconId.ToolBrush, 14f, EditorHudPalette.Accent);
        _titleRow.AddChild(_selectionIcon);

        _selectionTitleLabel = new Label
        {
            Name = "SelectionTitle",
            Text = string.Empty,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _titleRow.AddChild(_selectionTitleLabel);

        _kindBadge = new EditorHudChip(
            text: string.Empty,
            tone: EditorTone.Accent,
            icon: null,
            onClick: null,
            filled: false,
            scale: HudScale)
        {
            Name = "KindBadge",
            Visible = false,
        };
        _titleRow.AddChild(_kindBadge);

        // ---- Position (X, Y, Z) ----
        _posCaption = MakeCaption("Position", "Selection bounding-box centre in Quake units (Enter to apply)");
        Body.AddChild(_posCaption);

        _posRow = new HBoxContainer { Name = "PositionRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_posRow);

        (_posXTag, _posX) = BuildAxisField(_posRow, "X", EditorHudPalette.AxisX, "World X centre (Enter to move)",
            OnPositionSubmitted, OnPositionInputGuiEvent, OnPositionFocusExited);
        (_posYTag, _posY) = BuildAxisField(_posRow, "Y", EditorHudPalette.AxisY, "World Y centre (Enter to move)",
            OnPositionSubmitted, OnPositionInputGuiEvent, OnPositionFocusExited);
        (_posZTag, _posZ) = BuildAxisField(_posRow, "Z", EditorHudPalette.AxisZ, "World Z centre (Enter to move)",
            OnPositionSubmitted, OnPositionInputGuiEvent, OnPositionFocusExited);

        // ---- Size (W, D, H) ----
        _sizeCaption = MakeCaption("Size", "Selection extents W × D × H in Quake units (Enter to resize)");
        Body.AddChild(_sizeCaption);

        _sizeRow = new HBoxContainer { Name = "SizeRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_sizeRow);

        (_sizeWTag, _sizeW) = BuildAxisField(_sizeRow, "W", EditorHudPalette.AxisX, "Width along X (Enter to resize)",
            OnSizeSubmitted, OnSizeInputGuiEvent, OnSizeFocusExited);
        (_sizeDTag, _sizeD) = BuildAxisField(_sizeRow, "D", EditorHudPalette.AxisY, "Depth along Y (Enter to resize)",
            OnSizeSubmitted, OnSizeInputGuiEvent, OnSizeFocusExited);
        (_sizeHTag, _sizeH) = BuildAxisField(_sizeRow, "H", EditorHudPalette.AxisZ, "Height along Z (Enter to resize)",
            OnSizeSubmitted, OnSizeInputGuiEvent, OnSizeFocusExited);

        // ---- Turn (-90°, +90°, typed yaw) ----
        _turnRow = new HBoxContainer { Name = "TurnRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_turnRow);

        _turnCaption = MakeCaption("Turn", "Rotate selection around Z axis about its centre");
        _turnRow.AddChild(_turnCaption);

        _turnMinus90Btn = new EditorHudButton("-90°", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "TurnMinus90",
            TooltipText = "Rotate selection -90° around Z",
        };
        _turnMinus90Btn.Pressed += () => CommitRotate(-90f);
        _turnRow.AddChild(_turnMinus90Btn);

        _turnPlus90Btn = new EditorHudButton("+90°", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "TurnPlus90",
            TooltipText = "Rotate selection +90° around Z",
        };
        _turnPlus90Btn.Pressed += () => CommitRotate(90f);
        _turnRow.AddChild(_turnPlus90Btn);

        _turnYaw = MakeNumericLineEdit("TurnYaw", "0°", "Type Z yaw degrees and press Enter to rotate");
        _turnYaw.TextSubmitted += OnTurnYawSubmitted;
        _turnYaw.GuiInput += OnTurnYawGuiEvent;
        _turnYaw.FocusExited += OnTurnYawFocusExited;
        _turnRow.AddChild(_turnYaw);

        // ---- Separator ----
        _propsSeparator = new HSeparator { Name = "PropsSeparator", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_propsSeparator);

        // ---- Material ----
        _materialSection = new VBoxContainer { Name = "MaterialSection", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_materialSection);

        _materialHeaderRow = new HBoxContainer { Name = "MaterialHeader", MouseFilter = MouseFilterEnum.Ignore };
        _materialSection.AddChild(_materialHeaderRow);

        _materialCaption = MakeCaption("Material", "Shared material across selected surfaces");
        _materialHeaderRow.AddChild(_materialCaption);

        _materialNameLabel = new Label
        {
            Name = "MaterialName",
            Text = "(none)",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _materialHeaderRow.AddChild(_materialNameLabel);

        _materialButtonsRow = new HBoxContainer { Name = "MaterialButtons", MouseFilter = MouseFilterEnum.Ignore };
        _materialSection.AddChild(_materialButtonsRow);

        _pickShaderBtn = new EditorHudButton("Pick", EditorIconId.ToolShader, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "PickMaterial",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Switch to Shader eyedropper mode (editor_tool Shader; editor_mode PickShader)",
        };
        _pickShaderBtn.Pressed += () => RunCommand("editor_tool Shader; editor_mode PickShader");
        _materialButtonsRow.AddChild(_pickShaderBtn);

        _browseShaderBtn = new EditorHudButton("Browse…", EditorIconId.ActionSearch, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "BrowseMaterial",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Open shader browser gallery (editor_shader browse)",
        };
        _browseShaderBtn.Pressed += () => RunCommand("editor_shader browse");
        _materialButtonsRow.AddChild(_browseShaderBtn);

        // ---- Kind (Structural / Detail) ----
        _kindSection = new HBoxContainer { Name = "KindSection", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_kindSection);

        _kindCaption = MakeCaption("Kind", "Structural brushes seal vis; detail brushes do not");
        _kindCaption.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _kindSection.AddChild(_kindCaption);

        _kindSegment = new EditorSegmentedControl { Name = "KindSegment", HudScale = HudScale };
        _kindSegment.SetItems(new[]
        {
            new EditorSegmentItem(SegStructural, "Structural", Tooltip: "Mark selected brushes structural"),
            new EditorSegmentItem(SegDetail, "Detail", Tooltip: "Mark selected brushes detail"),
        });
        _kindSegment.SelectionChanged += OnKindSegmentChanged;
        _kindSection.AddChild(_kindSegment);

        // ---- Group ----
        _groupSection = new VBoxContainer { Name = "GroupSection", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_groupSection);

        _groupRow = new HBoxContainer { Name = "GroupRow", MouseFilter = MouseFilterEnum.Ignore };
        _groupSection.AddChild(_groupRow);

        _groupCaption = MakeCaption("Group", "Named group membership (saved in .vmap)");
        _groupRow.AddChild(_groupCaption);

        _groupNameLabel = new Label
        {
            Name = "GroupName",
            Text = EditorInspectorModel.NoGroupLabel,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _groupRow.AddChild(_groupNameLabel);

        _groupEditBtn = new EditorHudButton("Group…", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "GroupButton",
            TooltipText = "Assign selection to a named group or ungroup (editor_group)",
        };
        _groupEditBtn.Pressed += ToggleGroupEditor;
        _groupRow.AddChild(_groupEditBtn);

        _groupEditRow = new HBoxContainer
        {
            Name = "GroupEditRow",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _groupSection.AddChild(_groupEditRow);

        _groupInput = new LineEdit
        {
            Name = "GroupNameInput",
            PlaceholderText = "Group name…",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SelectAllOnFocus = true,
            CaretBlink = true,
            TooltipText = "Type a group name and press Enter (editor_group <name>)",
        };
        _groupInput.TextSubmitted += OnGroupSubmitted;
        _groupInput.GuiInput += OnGroupInputGuiEvent;
        _groupEditRow.AddChild(_groupInput);

        _groupApplyBtn = new EditorHudButton("Set", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "GroupApply",
            TooltipText = "Assign selection to this group",
        };
        _groupApplyBtn.Pressed += CommitGroupInput;
        _groupEditRow.AddChild(_groupApplyBtn);

        _groupClearBtn = new EditorHudButton("Off", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "GroupOff",
            TooltipText = "Remove selection from its group (editor_group off)",
        };
        _groupClearBtn.Pressed += () =>
        {
            RunCommand("editor_group off");
            CloseGroupEditor();
        };
        _groupEditRow.AddChild(_groupClearBtn);

        // ---- Quick actions (2x3 grid) ----
        _actionsSeparator = new HSeparator { Name = "ActionsSeparator", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_actionsSeparator);

        _actionsGrid = new GridContainer
        {
            Name = "QuickActionsGrid",
            Columns = 2,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_actionsGrid);

        _duplicateBtn = MakeActionButton("Duplicate", EditorIconId.ActionCopy,
            "Copy selection and enter paste mode (editor_select copy; editor_select paste)",
            () => RunCommand("editor_select copy; editor_select paste"));
        _turn90Btn = MakeActionButton("Turn 90°", EditorIconId.ModeRotate,
            "Rotate selection +90° around Z",
            () => CommitRotate(90f));
        _hideBtn = MakeActionButton("Hide", EditorIconId.ActionHide,
            "Hide selected objects (editor_hide)",
            () => RunCommand("editor_hide"));
        _isolateBtn = MakeActionButton("Isolate", EditorIconId.ActionShowAll,
            "Hide everything except selection (editor_hide unselected)",
            () => RunCommand("editor_hide unselected"));
        _focusBtn = MakeActionButton("Focus", EditorIconId.ActionSearch,
            "Frame camera on current selection (editor_focus)",
            OnFocusPressed);
        _deleteBtn = MakeActionButton("Delete", EditorIconId.ActionDelete,
            "Delete selected objects (editor_select delete)",
            () => RunCommand("editor_select delete"));

        _actionsGrid.AddChild(_duplicateBtn);
        _actionsGrid.AddChild(_turn90Btn);
        _actionsGrid.AddChild(_hideBtn);
        _actionsGrid.AddChild(_isolateBtn);
        _actionsGrid.AddChild(_focusBtn);
        _actionsGrid.AddChild(_deleteBtn);

        _initialized = true;
        ApplyInspectorChrome();
    }

    /// <summary>Console command sink for material/group/quick-action commands.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Undoable op sink routed to <c>EditorController.CommitOp</c> + world refresh.</summary>
    public Func<IVmapOp, bool>? ApplyOpSink { get; set; }

    /// <summary>Callback to frame the 3D fly camera onto the current selection.</summary>
    public Action? FocusSelectionCallback { get; set; }

    /// <summary>Most recently synchronized read-only selection summary.</summary>
    public EditorInspectorSnapshot CurrentSnapshot => _lastSnapshot;

    /// <summary>True while any numeric or group <see cref="LineEdit"/> inside the Inspector holds keyboard focus.</summary>
    public bool HasTextInputFocus =>
        _posX.HasFocus() || _posY.HasFocus() || _posZ.HasFocus()
        || _sizeW.HasFocus() || _sizeD.HasFocus() || _sizeH.HasFocus()
        || _turnYaw.HasFocus() || _groupInput.HasFocus();

    /// <summary>
    /// Incrementally sync the Inspector against <paramref name="snapshot"/> and live document context.
    /// Auto-hides cleanly when <see cref="EditorInspectorSnapshot.HasSelection"/> is false and skips
    /// overwriting any <see cref="LineEdit"/> the user is actively editing.
    /// </summary>
    public void Sync(
        in EditorInspectorSnapshot snapshot,
        VmapDocument? doc = null,
        IReadOnlyList<VmapSelection>? selection = null,
        EntityDefs? defs = null,
        bool textureLock = true)
    {
        _doc = doc;
        _selection = selection;
        _defs = defs;
        _textureLock = textureLock;

        if (!snapshot.HasSelection)
        {
            Clear();
            return;
        }

        if (!Visible)
            Visible = true;

        bool changed = !_hasSnapshot || snapshot != _lastSnapshot;
        _lastSnapshot = snapshot;
        _hasSnapshot = true;

        if (!changed)
            return;

        bool layoutChanged = false;

        SetHeaderTitle(Ellipsize(snapshot.SelectionTitle, 20));
        _selectionIcon.IconId = snapshot.PrimaryIcon;
        _selectionTitleLabel.Text = snapshot.SelectionTitle;
        _selectionTitleLabel.TooltipText = snapshot.SelectionTitle;

        bool showBadge = snapshot.SelectionKindLabel.Length > 0;
        if (_kindBadge.Visible != showBadge)
        {
            _kindBadge.Visible = showBadge;
            layoutChanged = true;
        }
        if (showBadge)
            _kindBadge.SetText(snapshot.SelectionKindLabel);

        // Position & Size inputs (guarded against active editing)
        SetPositionEditable(snapshot.HasBounds);
        if (!AnyFocused(_posX, _posY, _posZ))
            WritePositionFields(in snapshot);

        SetSizeEditable(snapshot.CanResize);
        if (!AnyFocused(_sizeW, _sizeD, _sizeH))
            WriteSizeFields(in snapshot);

        _turnMinus90Btn.Disabled = !snapshot.HasBounds;
        _turnPlus90Btn.Disabled = !snapshot.HasBounds;
        _turnYaw.Editable = snapshot.HasBounds;
        _turn90Btn.Disabled = !snapshot.HasBounds;
        if (!_turnYaw.HasFocus())
            _turnYaw.Text = string.Empty;

        // Material section
        bool showMaterial = snapshot.BrushCount > 0 || snapshot.PatchCount > 0
                            || !string.IsNullOrEmpty(snapshot.PrimaryMaterial);
        if (_materialSection.Visible != showMaterial)
        {
            _materialSection.Visible = showMaterial;
            layoutChanged = true;
        }
        if (showMaterial)
        {
            string displayMat = EditorInspectorModel.FormatDisplayMaterial(snapshot.PrimaryMaterial);
            _materialNameLabel.Text = displayMat;
            _materialNameLabel.TooltipText = string.IsNullOrWhiteSpace(snapshot.PrimaryMaterial)
                ? "No material assigned"
                : snapshot.MaterialFaceCount > 0
                    ? $"{snapshot.PrimaryMaterial} ({snapshot.MaterialFaceCount} surface{(snapshot.MaterialFaceCount == 1 ? "" : "s")})"
                    : snapshot.PrimaryMaterial;
        }

        // Structural / Detail toggle (shown when brushes are selected)
        bool showKind = snapshot.BrushCount > 0;
        if (_kindSection.Visible != showKind)
        {
            _kindSection.Visible = showKind;
            layoutChanged = true;
        }
        if (showKind)
        {
            string segId = snapshot.IsDetail switch
            {
                false => SegStructural,
                true => SegDetail,
                null => string.Empty,
            };
            _kindSegment.Select(segId, notify: false);
        }

        // Group row
        string groupText = snapshot.GroupMemberCount > 0
                           && !string.Equals(snapshot.GroupName, EditorInspectorModel.NoGroupLabel, StringComparison.Ordinal)
                           && !string.Equals(snapshot.GroupName, EditorInspectorModel.MixedLabel, StringComparison.Ordinal)
            ? $"{snapshot.GroupName} · {snapshot.GroupMemberCount}"
            : snapshot.GroupName;
        _groupNameLabel.Text = groupText;
        _groupNameLabel.TooltipText = groupText;
        _groupClearBtn.Disabled = string.Equals(snapshot.GroupName, EditorInspectorModel.NoGroupLabel, StringComparison.Ordinal);

        if (layoutChanged)
            SnapPanelHeight();
    }

    /// <summary>Hide the Inspector and clear cached state (called when nothing is selected or leaving EDIT).</summary>
    public void Clear()
    {
        if (_groupEditRow.Visible)
            CloseGroupEditor();

        if (HasTextInputFocus)
            ReleaseChildInputFocus();

        _doc = null;
        _selection = null;
        _defs = null;
        _lastSnapshot = EditorInspectorSnapshot.Empty;
        _hasSnapshot = false;

        if (Visible)
            Visible = false;
    }

    public override void ApplyHudScale(float scale)
    {
        base.ApplyHudScale(scale);
        ApplyInspectorChrome();
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        ApplyInspectorChrome();
    }

    private void ApplyInspectorChrome()
    {
        if (!_initialized)
            return;

        float s = HudScale;
        int widthPx = EditorHudStyle.Px(BaseWidthPx, s);
        int rightMargin = EditorHudStyle.Px(RightMarginPx, s);
        int topOffset = EditorHudStyle.Px(TopOffsetPx, s);

        OffsetRight = -rightMargin;
        OffsetLeft = -(rightMargin + widthPx);
        OffsetTop = topOffset;
        OffsetBottom = topOffset;
        CustomMinimumSize = new Vector2(widthPx, 0f);

        SetBodyPadding(EditorHudStyle.Px(8, s), EditorHudStyle.Px(7, s));
        Body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));

        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s);
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        int smallPx = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s);

        _titleRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _selectionIcon.IconSize = EditorHudStyle.Px(14, s);
        _selectionTitleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, bodyPx);
        _selectionTitleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _selectionTitleLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        _kindBadge.HudScale = s;

        StyleCaption(_posCaption, captionPx);
        StyleCaption(_sizeCaption, captionPx);
        StyleCaption(_turnCaption, captionPx);
        StyleCaption(_materialCaption, captionPx);
        StyleCaption(_kindCaption, captionPx);
        StyleCaption(_groupCaption, captionPx);

        int gap4 = EditorHudStyle.Px(4, s);
        _posRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _sizeRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _turnRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _materialSection.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _materialHeaderRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _materialButtonsRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _kindSection.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _groupSection.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _groupRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _groupEditRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, gap4);
        _actionsGrid.AddThemeConstantOverride(PropHSeparation, gap4);
        _actionsGrid.AddThemeConstantOverride(PropVSeparation, gap4);

        StyleAxisTag(_posXTag, EditorHudPalette.AxisX, smallPx);
        StyleAxisTag(_posYTag, EditorHudPalette.AxisY, smallPx);
        StyleAxisTag(_posZTag, EditorHudPalette.AxisZ, smallPx);
        StyleAxisTag(_sizeWTag, EditorHudPalette.AxisX, smallPx);
        StyleAxisTag(_sizeDTag, EditorHudPalette.AxisY, smallPx);
        StyleAxisTag(_sizeHTag, EditorHudPalette.AxisZ, smallPx);

        StyleBoxFlat inputNormal = MakeCompactInputBox(focused: false, s);
        StyleBoxFlat inputFocus = MakeCompactInputBox(focused: true, s);
        foreach (LineEdit le in new[] { _posX, _posY, _posZ, _sizeW, _sizeD, _sizeH, _turnYaw, _groupInput })
        {
            le.AddThemeStyleboxOverride(EditorHudStyle.PropNormal, inputNormal);
            le.AddThemeStyleboxOverride(EditorHudStyle.PropFocus, inputFocus);
            le.AddThemeStyleboxOverride(EditorHudStyle.PropReadOnly, inputNormal);
            le.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        }

        _materialNameLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _materialNameLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        _groupNameLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _groupNameLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);

        _kindSegment.HudScale = s;

        foreach (EditorHudButton btn in new[]
        {
            _turnMinus90Btn, _turnPlus90Btn,
            _pickShaderBtn, _browseShaderBtn,
            _groupEditBtn, _groupApplyBtn, _groupClearBtn,
            _duplicateBtn, _turn90Btn, _hideBtn, _isolateBtn, _focusBtn, _deleteBtn,
        })
        {
            btn.HudScale = s;
        }

        SnapPanelHeight();
    }

    // ---- Edit commit handlers ----

    private void OnPositionSubmitted(string _)
    {
        CommitPositionInputs();
    }

    private void CommitPositionInputs()
    {
        if (_doc is null || _selection is null || !_lastSnapshot.HasBounds)
            return;

        if (!EditorInspectorModel.TryParseCoord(_posX.Text, out float x)
            || !EditorInspectorModel.TryParseCoord(_posY.Text, out float y)
            || !EditorInspectorModel.TryParseCoord(_posZ.Text, out float z))
        {
            WritePositionFields(in _lastSnapshot);
            ReleaseIfFocused(_posX, _posY, _posZ);
            return;
        }

        IVmapOp? op = EditorInspectorModel.BuildMoveToCenterOp(
            _doc, _selection, new NVec3(x, y, z), _textureLock, _defs);
        ReleaseIfFocused(_posX, _posY, _posZ);

        if (op is not null && ApplyOp(op))
            RefreshAfterOp();
        else
            WritePositionFields(in _lastSnapshot);
    }

    private void OnPositionInputGuiEvent(LineEdit source, InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Keycode: Key.Escape })
        {
            WritePositionFields(in _lastSnapshot);
            ReleaseIfFocused(_posX, _posY, _posZ);
            source.AcceptEvent();
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void OnPositionFocusExited()
        => Callable.From(RevertPositionIfUnfocused).CallDeferred();

    private void RevertPositionIfUnfocused()
    {
        if (!GodotObject.IsInstanceValid(this) || !_hasSnapshot)
            return;
        if (!AnyFocused(_posX, _posY, _posZ))
            WritePositionFields(in _lastSnapshot);
    }

    private void OnSizeSubmitted(string _)
    {
        CommitSizeInputs();
    }

    private void CommitSizeInputs()
    {
        if (_doc is null || _selection is null || !_lastSnapshot.CanResize)
            return;

        if (!EditorInspectorModel.TryParseCoord(_sizeW.Text, out float w)
            || !EditorInspectorModel.TryParseCoord(_sizeD.Text, out float d)
            || !EditorInspectorModel.TryParseCoord(_sizeH.Text, out float h))
        {
            WriteSizeFields(in _lastSnapshot);
            ReleaseIfFocused(_sizeW, _sizeD, _sizeH);
            return;
        }

        ScaleSelectionOp? op = EditorInspectorModel.BuildResizeOp(
            _doc, _selection, new NVec3(w, d, h), _textureLock, _defs);
        ReleaseIfFocused(_sizeW, _sizeD, _sizeH);

        if (op is not null && ApplyOp(op))
            RefreshAfterOp();
        else
            WriteSizeFields(in _lastSnapshot);
    }

    private void OnSizeInputGuiEvent(LineEdit source, InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Keycode: Key.Escape })
        {
            WriteSizeFields(in _lastSnapshot);
            ReleaseIfFocused(_sizeW, _sizeD, _sizeH);
            source.AcceptEvent();
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void OnSizeFocusExited()
        => Callable.From(RevertSizeIfUnfocused).CallDeferred();

    private void RevertSizeIfUnfocused()
    {
        if (!GodotObject.IsInstanceValid(this) || !_hasSnapshot)
            return;
        if (!AnyFocused(_sizeW, _sizeD, _sizeH))
            WriteSizeFields(in _lastSnapshot);
    }

    private void OnTurnYawSubmitted(string raw)
    {
        if (EditorInspectorModel.TryParseAngle(raw, out float degrees)
            || EditorInspectorModel.TryParseCoord(raw, out degrees))
        {
            CommitRotate(degrees);
        }

        _turnYaw.Text = string.Empty;
        if (_turnYaw.HasFocus())
            _turnYaw.ReleaseFocus();
    }

    private void OnTurnYawGuiEvent(InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Keycode: Key.Escape })
        {
            _turnYaw.Text = string.Empty;
            if (_turnYaw.HasFocus())
                _turnYaw.ReleaseFocus();
            _turnYaw.AcceptEvent();
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void OnTurnYawFocusExited()
        => _turnYaw.Text = string.Empty;

    private void CommitRotate(float degrees)
    {
        if (_doc is null || _selection is null || !_lastSnapshot.HasBounds)
            return;

        IVmapOp? op = EditorInspectorModel.BuildRotateOp(
            _doc, _selection, NVec3.UnitZ, degrees, _textureLock, _defs);
        if (op is not null && ApplyOp(op))
            RefreshAfterOp();
    }

    private void OnKindSegmentChanged(string segmentId)
    {
        if (_doc is null || _selection is null || _lastSnapshot.BrushCount <= 0)
            return;

        bool detail = string.Equals(segmentId, SegDetail, StringComparison.Ordinal);
        IVmapOp? op = EditorInspectorModel.BuildSetDetailOp(_doc, _selection, detail);
        if (op is not null && ApplyOp(op))
            RefreshAfterOp();
    }

    // ---- Group inline editor ----

    private void ToggleGroupEditor()
    {
        if (_groupEditRow.Visible)
        {
            CloseGroupEditor();
            return;
        }

        string current = _lastSnapshot.GroupName;
        bool hasSingleGroup = !string.IsNullOrWhiteSpace(current)
                              && !string.Equals(current, EditorInspectorModel.NoGroupLabel, StringComparison.Ordinal)
                              && !string.Equals(current, EditorInspectorModel.MixedLabel, StringComparison.Ordinal);
        _groupInput.Text = hasSingleGroup ? current : string.Empty;
        _groupEditRow.Visible = true;
        SyncInteractivity();
        SnapPanelHeight();
        if (IsInteractive)
            _groupInput.GrabFocus();
    }

    private void CloseGroupEditor()
    {
        if (_groupInput.HasFocus())
            _groupInput.ReleaseFocus();
        _groupEditRow.Visible = false;
        SnapPanelHeight();
    }

    private void OnGroupSubmitted(string _) => CommitGroupInput();

    private void CommitGroupInput()
    {
        string name = _groupInput.Text.Trim();
        if (name.Length > 0)
            RunCommand($"editor_group {name}");
        CloseGroupEditor();
    }

    private void OnGroupInputGuiEvent(InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Keycode: Key.Escape })
        {
            CloseGroupEditor();
            _groupInput.AcceptEvent();
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void OnFocusPressed()
    {
        if (FocusSelectionCallback is not null)
            FocusSelectionCallback.Invoke();
        else
            RunCommand("editor_camera frame");
    }

    private void OnCollapsedChanged(bool collapsed)
    {
        if (collapsed && HasTextInputFocus)
            ReleaseChildInputFocus();
        SnapPanelHeight();
    }

    // ---- Helpers ----

    private bool ApplyOp(IVmapOp op) => ApplyOpSink?.Invoke(op) == true;

    private void RunCommand(string command)
    {
        if (!string.IsNullOrWhiteSpace(command))
            CommandSink?.Invoke(command);
    }

    private void RefreshAfterOp()
    {
        if (_doc is null || _selection is null)
            return;

        EditorInspectorSnapshot updated = EditorInspectorModel.BuildSnapshot(_doc, _selection, _defs);
        Sync(in updated, _doc, _selection, _defs, _textureLock);
    }

    private void WritePositionFields(in EditorInspectorSnapshot snapshot)
    {
        if (!snapshot.HasBounds)
        {
            _posX.Text = string.Empty;
            _posY.Text = string.Empty;
            _posZ.Text = string.Empty;
            return;
        }

        _posX.Text = EditorInspectorModel.FormatCoord(snapshot.Center.X);
        _posY.Text = EditorInspectorModel.FormatCoord(snapshot.Center.Y);
        _posZ.Text = EditorInspectorModel.FormatCoord(snapshot.Center.Z);
    }

    private void WriteSizeFields(in EditorInspectorSnapshot snapshot)
    {
        if (!snapshot.HasBounds)
        {
            _sizeW.Text = string.Empty;
            _sizeD.Text = string.Empty;
            _sizeH.Text = string.Empty;
            return;
        }

        _sizeW.Text = EditorInspectorModel.FormatCoord(snapshot.Size.X);
        _sizeD.Text = EditorInspectorModel.FormatCoord(snapshot.Size.Y);
        _sizeH.Text = EditorInspectorModel.FormatCoord(snapshot.Size.Z);
    }

    private void SetPositionEditable(bool editable)
    {
        _posX.Editable = editable;
        _posY.Editable = editable;
        _posZ.Editable = editable;
    }

    private void SetSizeEditable(bool editable)
    {
        _sizeW.Editable = editable;
        _sizeD.Editable = editable;
        _sizeH.Editable = editable;
    }

    private void SnapPanelHeight()
    {
        if (!_initialized)
            return;
        float w = EditorHudStyle.Px(BaseWidthPx, HudScale);
        Size = new Vector2(w, 0f);
    }

    private void ReleaseChildInputFocus()
    {
        ReleaseIfFocused(_posX, _posY, _posZ);
        ReleaseIfFocused(_sizeW, _sizeD, _sizeH);
        if (_turnYaw.HasFocus())
            _turnYaw.ReleaseFocus();
        if (_groupInput.HasFocus())
            _groupInput.ReleaseFocus();
    }

    private static bool AnyFocused(LineEdit a, LineEdit b, LineEdit c)
        => a.HasFocus() || b.HasFocus() || c.HasFocus();

    private static void ReleaseIfFocused(LineEdit a, LineEdit b, LineEdit c)
    {
        if (a.HasFocus()) a.ReleaseFocus();
        if (b.HasFocus()) b.ReleaseFocus();
        if (c.HasFocus()) c.ReleaseFocus();
    }

    private static (Label Tag, LineEdit Input) BuildAxisField(
        HBoxContainer parentRow,
        string axisLabel,
        Color axisColor,
        string tooltip,
        LineEdit.TextSubmittedEventHandler onSubmitted,
        Action<LineEdit, InputEvent> onGuiInput,
        Action onFocusExited)
    {
        var cell = new HBoxContainer
        {
            Name = $"Field_{axisLabel}",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        cell.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 3);
        parentRow.AddChild(cell);

        var tag = new Label
        {
            Name = $"Axis_{axisLabel}",
            Text = axisLabel,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        tag.AddThemeColorOverride(EditorHudStyle.PropFontColor, axisColor);
        cell.AddChild(tag);

        LineEdit input = MakeNumericLineEdit($"Input_{axisLabel}", "0", tooltip);
        input.TextSubmitted += onSubmitted;
        input.GuiInput += ev => onGuiInput(input, ev);
        input.FocusExited += onFocusExited;
        cell.AddChild(input);

        return (tag, input);
    }

    private static LineEdit MakeNumericLineEdit(string name, string placeholder, string tooltip) => new()
    {
        Name = name,
        PlaceholderText = placeholder,
        TooltipText = tooltip,
        SizeFlagsHorizontal = SizeFlags.ExpandFill,
        SelectAllOnFocus = true,
        CaretBlink = true,
    };

    private static Label MakeCaption(string text, string tooltip) => new()
    {
        Name = $"Caption_{text}",
        Text = text,
        TooltipText = tooltip,
        VerticalAlignment = VerticalAlignment.Center,
        MouseFilter = MouseFilterEnum.Ignore,
    };

    private EditorHudButton MakeActionButton(string label, EditorIconId icon, string tooltip, Action onPressed)
    {
        var btn = new EditorHudButton(label, icon, keyHint: null, compact: true, scale: HudScale)
        {
            Name = $"Action_{label.Replace(" ", string.Empty).Replace("°", string.Empty)}",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ContentAlignment = BoxContainer.AlignmentMode.Begin,
            TooltipText = tooltip,
        };
        btn.Pressed += onPressed;
        return btn;
    }

    private static void StyleCaption(Label label, int fontPx)
    {
        label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
    }

    private static void StyleAxisTag(Label tag, Color color, int fontPx)
    {
        tag.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
        tag.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        if (EditorHudStyle.BoldFont is { } bold)
            tag.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
    }

    private static StyleBoxFlat MakeCompactInputBox(bool focused, float scale)
    {
        StyleBoxFlat box = EditorHudStyle.MakeInputBox(focused, scale);
        box.ContentMarginLeft = EditorHudStyle.Px(4, scale);
        box.ContentMarginRight = EditorHudStyle.Px(4, scale);
        box.ContentMarginTop = EditorHudStyle.Px(2, scale);
        box.ContentMarginBottom = EditorHudStyle.Px(2, scale);
        return box;
    }

    private static string Ellipsize(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return text;
        return string.Concat(text.AsSpan(0, Math.Max(1, maxChars - 1)), "…");
    }
}
