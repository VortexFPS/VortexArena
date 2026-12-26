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
/// The room card on the left of the Edit page: style, seed, dials and layers of one room, where they differ from the map.
/// Clicking a piece or a wall in the 3D view picks the room. Single pieces are edited with <see cref="EditorDecorEditPanel"/>.
/// Zero <c>_Process</c> nodes and zero raw string-keyed Godot calls (<c>XG0001</c> clean).
/// </summary>
public sealed partial class EditorDecorRoomPanel : Control
{
    public const float TopOffsetPx = 86f;
    public const float BottomMarginPx = EditorStatusBar.BaseHeight + 12f;
    public const float SideMarginPx = 10f;
    public const float LeftWidthPx = 316f;

    // ---- Left Panel: ----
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
    private readonly EditorHudButton _fixDetectionBtn;

    // Orphaned Overrides Card
    private readonly PanelContainer _orphanCard;
    private readonly VBoxContainer _orphanCol;
    private readonly Label _orphanTitle;
    private readonly Label _orphanListLabel;
    private readonly EditorHudButton _cleanOrphansBtn;

    // ---- Cached state ----
    private readonly List<int> _roomOptionIds = new();
    private readonly List<string> _roomThemeOptionIds = new();

    private VmapDocument? _document;
    private InterpretedMap? _map;
    private DecorThemeCatalog _catalog = DecorThemeCatalog.Empty;
    private DecorSolution? _solution;
    private DecorWorkspaceState _state = new();

    private float _hudScale = 1f;
    private bool _interactive = true;
    private bool _syncingUi;
    private uint _builtDecorVersion = uint.MaxValue;
    private string _builtSolutionFp = "\0";
    private int _builtSelectedRoomId = int.MinValue;

    public EditorDecorRoomPanel()
    {
        Name = "EditorDecorRoomPanel";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // =========================================================================
        //  Room Card
        // =========================================================================
        _roomPanel = new EditorHudPanel
        {
            PanelId = "decor.edit.room",
            Name = "EditRoomPanel",
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            GrowHorizontal = GrowDirection.End,
            GrowVertical = GrowDirection.Both,
        };
        _roomPanel.ConfigureHeader("Room", EditorIconId.WorkspaceDecorate, collapsible: true, closable: false);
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

        _layersHeader = MakeSectionHeader("LAYERS IN THIS ROOM", EditorHudPalette.DimText);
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

        _fixDetectionBtn = new EditorHudButton("Wrong room or surface? Fix detection", EditorIconId.ActionSearch, compact: true, scale: _hudScale)
        {
            Name = "FixDetectionButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Shows how the map was read: rooms, doorways, pillars, floors and walls. Correct what was read wrong",
        };
        _fixDetectionBtn.Pressed += () => FixDetectionRequested?.Invoke();
        _roomContent.AddChild(_fixDetectionBtn);

        // ---- Orphaned Overrides Notice ----
        _orphanCard = new PanelContainer { Name = "OrphanedOverridesCard", Visible = false, MouseFilter = MouseFilterEnum.Ignore };
        _roomContent.AddChild(_orphanCard);

        _orphanCol = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _orphanCard.AddChild(_orphanCol);

        _orphanTitle = MakeSectionHeader("EDITS WITHOUT A PIECE", EditorHudPalette.Warn);
        _orphanCol.AddChild(_orphanTitle);

        _orphanListLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _orphanCol.AddChild(_orphanListLabel);

        _cleanOrphansBtn = new EditorHudButton("Forget them", EditorIconId.ActionDelete, compact: true, scale: _hudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Removes these edits in one undoable step",
        };
        _cleanOrphansBtn.Pressed += () =>
        {
            if (_document is null || _solution is null)
                return;
            OpSubmitted?.Invoke(DecorWorkspaceModel.BuildRemoveStaleOverridesOp(_document, _solution), null);
        };
        _orphanCol.AddChild(_cleanOrphansBtn);

        ApplyHudScale(1f);
    }

    // =============================================================================================
    //  Public Events & Properties
    // =============================================================================================

    /// <summary>Emitted with <c>(op, roomScopeHint)</c>. Non-null <c>roomScopeHint</c> triggers fast per-room solve.</summary>
    public event Action<IVmapOp, int?>? OpSubmitted;
    public event Action<int>? RoomSelected;
    public event Action<NVec3, NVec3>? FlyToRequested;
    public event Action? FixDetectionRequested;

    public bool HasTextInputFocus => false;

    public bool ContainsPoint(Vector2 screenPos)
        => Visible && _roomPanel.ContainsPoint(screenPos);

    public void SetInteractive(bool interactive)
    {
        _interactive = interactive;
        _roomPanel.SetInteractive(interactive);
    }

    public void ApplyHudScale(float scale)
    {
        _hudScale = EditorHudStyle.ClampScale(scale);
        _roomPanel.ApplyHudScale(_hudScale);
        ApplyChrome();
    }

    public void RefreshChrome()
    {
        _roomPanel.RefreshChrome();
        ApplyChrome();
    }

    /// <summary>Change-gated sync from <see cref="EditorDecorateWorkspace"/>.</summary>
    public void Sync(
        VmapDocument? doc,
        InterpretedMap? map,
        DecorThemeCatalog catalog,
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

        bool changed = decorVer != _builtDecorVersion
            || !string.Equals(solFp, _builtSolutionFp, StringComparison.Ordinal)
            || _state.SelectedRoomId != _builtSelectedRoomId;

        if (!changed)
            return;

        _syncingUi = true;
        try
        {
            RefreshRoomCard();
            RefreshOrphanCard();
        }
        finally
        {
            _syncingUi = false;
        }

        _builtDecorVersion = decorVer;
        _builtSolutionFp = solFp;
        _builtSelectedRoomId = _state.SelectedRoomId;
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

    private void RefreshOrphanCard()
    {
        IReadOnlyList<DecorOrphanedOverride> orphans = DecorWorkspaceModel.GetOrphanedOverrides(_solution);
        _orphanCard.Visible = orphans.Count > 0;
        if (orphans.Count == 0)
            return;

        _orphanListLabel.Text = orphans.Count == 1
            ? "One edit belongs to a piece that this style does not make. It comes back with the style it was made in."
            : string.Create(CultureInfo.InvariantCulture, $"{orphans.Count} edits belong to pieces that this style does not make. They come back with the style they were made in.");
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
        Sync(_document, _map, _catalog, _solution, _state, Visible);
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

        _roomPanel.OffsetLeft = margin;
        _roomPanel.OffsetRight = margin + lw;
        _roomPanel.OffsetTop = top;
        _roomPanel.OffsetBottom = -bottom;
        _roomPanel.CustomMinimumSize = new Vector2(lw, 0f);

        int sep = EditorHudStyle.Px(5, s);
        _roomContent.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _roomPickerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _roomThemeRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _layersList.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, s));
        _orphanCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));

        StyleBoxFlat orphanBox = EditorHudStyle.MakePanelBox(s, raised: true, padH: 7f, padV: 6f);
        orphanBox.BorderColor = EditorHudPalette.Warn;
        orphanBox.BorderWidthLeft = EditorHudStyle.Px(3, s);
        _orphanCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, orphanBox);

        int keyPx = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s);

        ApplySectionFont(_layersHeader, s);
        ApplySectionFont(_orphanTitle, s);

        _orphanListLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _orphanListLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);

        _roomFocusBtn.HudScale = s;
        _roomStatusChip.HudScale = s;
        _roomRerollBtn.HudScale = s;
        _resetRoomBtn.HudScale = s;
        _fixDetectionBtn.HudScale = s;
        _cleanOrphansBtn.HudScale = s;

        _roomDetailRow.ApplyScale(s);
        _roomWearRow.ApplyScale(s);
        _roomClutterRow.ApplyScale(s);
        _roomGreeneryRow.ApplyScale(s);
        _roomWarmthRow.ApplyScale(s);
        _roomBrightnessRow.ApplyScale(s);

        for (int i = 0; i < _layerRows.Count; i++)
            _layerRows[i].ApplyScale(s);
    }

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
        private bool _suppress, _held;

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
            Root = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };

            var top = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            Root.AddChild(top);

            _title = new Label { Text = title, SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            top.AddChild(_title);

            _value = new Label { HorizontalAlignment = HorizontalAlignment.Right, MouseFilter = MouseFilterEnum.Ignore };
            top.AddChild(_value);

            _resetBtn = new EditorHudButton("↺", icon: null, compact: true)
            {
                Visible = false,
                TooltipText = $"Reset room '{title}' back to map default",
            };
            _resetBtn.Pressed += onReset;
            top.AddChild(_resetBtn);

            _slider = new HSlider
            {
                MinValue = min,
                MaxValue = max,
                Step = step,
                // The wheel scrolls the panel.
                Scrollable = false,
                FocusMode = FocusModeEnum.None,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
            };
            // The number follows the hand; the room is decorated again, and one undo step made, on letting go.
            _slider.DragStarted += () => _held = true;
            _slider.DragEnded += moved =>
            {
                _held = false;
                if (moved)
                    onChanged((float)_slider.Value);
            };
            _slider.ValueChanged += v =>
            {
                _value.Text = _formatter((float)v);
                if (!_suppress && !_held)
                    onChanged((float)v);
            };
            Root.AddChild(_slider);
        }

        public VBoxContainer Root { get; }

        public void Sync(float value, bool overridden)
        {
            // A sync while the slider is held would pull it out of the hand. The button is asked as well, since a
            // panel hidden mid-drag never hears that it ended.
            if (_held && Input.IsMouseButtonPressed(MouseButton.Left))
                return;
            _held = false;
            _suppress = true;
            _slider.Value = Math.Clamp(value, (float)_slider.MinValue, (float)_slider.MaxValue);
            _value.Text = _formatter((float)_slider.Value);
            _resetBtn.Visible = overridden;
            _title.AddThemeColorOverride(EditorHudStyle.PropFontColor, overridden ? EditorHudPalette.Bright : EditorHudPalette.FaintText);
            _value.AddThemeColorOverride(EditorHudStyle.PropFontColor, overridden ? EditorHudPalette.Accent : EditorHudPalette.DimText);
            _suppress = false;
        }

        public void ApplyScale(float scale)
        {
            Root.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(1, scale));
            int px = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, scale);
            _title.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _value.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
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

            _eyeBtn = new EditorHudButton("Show", EditorIconId.ActionShowAll, compact: true, scale: scale)
            {
                TooltipText = $"Toggle {DecorWorkspaceModel.LayerDisplayName(kind)} visibility in this room",
            };
            _eyeBtn.Pressed += () => onToggleVisible(!_visible);
            Row.AddChild(_eyeBtn);

            _diceBtn = new EditorHudButton("Roll", icon: null, compact: true, scale: scale)
            {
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
            _eyeBtn.SetLabel(info.Visible ? "On" : "Off");
            _eyeBtn.SetIcon(info.Visible ? EditorIconId.ActionShowAll : EditorIconId.ActionHide);
            _eyeBtn.IsActive = info.Visible;
            _nameLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, info.Visible ? EditorHudPalette.Text : EditorHudPalette.FaintText);
        }

        public void ApplyScale(float scale)
        {
            Row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, scale));
            int px = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, scale);
            _nameLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _countLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _countLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            _eyeBtn.HudScale = scale;
            _diceBtn.HudScale = scale;
        }
    }
}
