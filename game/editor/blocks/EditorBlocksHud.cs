using System;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Editor.Blocks;

/// <summary>
/// K4 Blocks HUD overlay (overhaul plan §8, mockup 5):
/// <list type="bullet">
///   <item>Top-left compact Blocks status bar (<c>Block size 32u</c>, facing cardinal, <c>Flying/Walking [F]</c>, reach).</item>
///   <item>Top-right compact onward card (block count + <c>Decorate [F8]</c> / <c>Play [F9]</c>).</item>
///   <item>Center Blocks crosshair label showing material/shape/meaning, live Hold-RMB Fill dimensions &amp;
///         block count (<c>Fill 4×2×3 Hollow (20 blocks)</c>), or red/amber refusal badge.</item>
///   <item>Bottom-center Shape Strip directly above the 9-slot Hotbar (<c>Block</c>, <c>Slab</c>, <c>Ramp</c>,
///         <c>Stairs</c>, <c>Pillar</c>, <c>Arch</c>, <c>R</c> rotation indicator, <c>16/32/64u</c> size chip,
///         fill mode chip, and <c>Convert to Brushes</c> button).</item>
///   <item>Bottom-center 9-slot Hotbar (<c>1</c>–<c>9</c>) with procedural isometric block tiles, meaning tags,
///         keycaps, and amber active highlight.</item>
///   <item>Bottom-left compact key hint bar (<c>LMB Break · RMB Place · Hold RMB Fill · Wheel Fill Mode · R Turn · E Palette · F Fly · Z Undo</c>).</item>
/// </list>
/// Zero <c>_Process</c> nodes: change-gated synchronization driven from <see cref="EditorBlocksWorkspace"/>.
/// </summary>
public sealed partial class EditorBlocksHud : Control
{
    private readonly HBoxContainer _topLeftPills;
    private readonly EditorHudChip _sizeTopChip;
    private readonly EditorHudChip _facingTopChip;
    private readonly EditorHudChip _flyTopChip;
    private readonly EditorHudChip _reachTopChip;

    private readonly PanelContainer _onwardCard;
    private readonly Label _blockCountLabel;
    private readonly Label _onwardSubLabel;
    private readonly EditorHudButton _decorateBtn;
    private readonly EditorHudButton _playBtn;

    private readonly CenterContainer _crosshairAnchor;
    private readonly PanelContainer _crosshairCard;
    private readonly HBoxContainer _crosshairTopRow;
    private readonly EditorIconRect _crosshairIcon;
    private readonly Label _crosshairTitle;
    private readonly Label _crosshairSubtitle;
    private readonly Label _crosshairHint;
    private readonly PanelContainer _refusalBadge;
    private readonly Label _refusalLabel;

    private readonly CenterContainer _bottomDockAnchor;
    private readonly VBoxContainer _bottomDockStack;
    private readonly PanelContainer _shapeStripPanel;
    private readonly HBoxContainer _shapeStripRow;
    private readonly Label _activeItemLabel;
    private readonly EditorHudButton[] _shapeButtons = new EditorHudButton[6];
    private readonly EditorHudChip _rotChip;
    private readonly EditorHudChip _fillModeChip;
    private readonly EditorHudChip _blockSizeChip;
    private readonly EditorHudButton _convertBtn;

    private readonly PanelContainer _hotbarPanel;
    private readonly HBoxContainer _hotbarRow;
    private readonly HotbarSlotView[] _slotViews = new HotbarSlotView[BlockBuildToolState.HotbarSlotCount];

    private readonly PanelContainer _hintBarPanel;
    private readonly Label _hintBarLabel;

    private float _hudScale = 1f;
    private bool _interactive;
    private int _lastStateVersion = -1;
    private int _lastBlockSize = -1;
    private int _lastBlockCount = -1;
    private int _lastReachBlocks = -1;
    private bool _lastIsFlying = true;
    private string _lastFacing = string.Empty;
    private BlocksAimReadout? _lastReadout;
    private bool _lastDragActive;

    public EditorBlocksHud()
    {
        Name = "EditorBlocksHud";
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // ---- 1. Top-left compact Blocks status pills (below TopBar) ----
        _topLeftPills = new HBoxContainer
        {
            Name = "BlocksTopPills",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorTop = 0f,
        };
        AddChild(_topLeftPills);

        _sizeTopChip = new EditorHudChip("Block size 32u", EditorTone.Neutral, EditorIconId.ActionGrid, onClick: CycleBlockSize);
        _topLeftPills.AddChild(_sizeTopChip);

        _facingTopChip = new EditorHudChip("Facing N", EditorTone.Neutral);
        _topLeftPills.AddChild(_facingTopChip);

        _flyTopChip = new EditorHudChip("Flying [F]", EditorTone.Accent, EditorIconId.WorkspaceFly, onClick: () => CommandSink?.Invoke("editor_block_fly"), filled: true);
        _topLeftPills.AddChild(_flyTopChip);

        _reachTopChip = new EditorHudChip("Reach 16 blocks", EditorTone.Neutral);
        _topLeftPills.AddChild(_reachTopChip);

        // ---- 2. Top-right onward card (Block count + Decorate F8 / Play F9) ----
        _onwardCard = new PanelContainer
        {
            Name = "BlocksOnwardCard",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            GrowHorizontal = GrowDirection.Begin,
        };
        AddChild(_onwardCard);

        var onwardCol = new VBoxContainer { Name = "Col", MouseFilter = MouseFilterEnum.Ignore };
        onwardCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 4);
        _onwardCard.AddChild(onwardCol);

        _blockCountLabel = new Label
        {
            Name = "BlockCount",
            Text = "0 blocks",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        onwardCol.AddChild(_blockCountLabel);

        _onwardSubLabel = new Label
        {
            Name = "OnwardSub",
            Text = "Block meanings feed Decorate automatically.",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        onwardCol.AddChild(_onwardSubLabel);

        var onwardBtns = new HBoxContainer { Name = "Buttons", MouseFilter = MouseFilterEnum.Ignore };
        onwardBtns.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 6);
        onwardCol.AddChild(onwardBtns);

        _decorateBtn = new EditorHudButton("Decorate", EditorIconId.WorkspaceDecorate, "F8", compact: true) { IsActive = true };
        _decorateBtn.Pressed += () => CommandSink?.Invoke("editor_workspace decorate");
        onwardBtns.AddChild(_decorateBtn);

        _playBtn = new EditorHudButton("Play", EditorIconId.WorkspacePlay, "F9", compact: true);
        _playBtn.Pressed += () => CommandSink?.Invoke("editor_workspace play");
        onwardBtns.AddChild(_playBtn);

        // ---- 3. Center Blocks crosshair label ----
        _crosshairAnchor = new CenterContainer
        {
            Name = "BlocksCrosshairAnchor",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 0.5f,
            AnchorBottom = 0.5f,
            GrowHorizontal = GrowDirection.Both,
            GrowVertical = GrowDirection.End,
        };
        AddChild(_crosshairAnchor);

        _crosshairCard = new PanelContainer
        {
            Name = "BlocksCrosshairCard",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _crosshairAnchor.AddChild(_crosshairCard);

        var chRows = new VBoxContainer { Name = "Rows", MouseFilter = MouseFilterEnum.Ignore };
        chRows.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 3);
        _crosshairCard.AddChild(chRows);

        _crosshairTopRow = new HBoxContainer
        {
            Name = "TopRow",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        chRows.AddChild(_crosshairTopRow);

        _crosshairIcon = new EditorIconRect(EditorIconId.WorkspaceBlocks, 13f, EditorHudPalette.Accent);
        _crosshairTopRow.AddChild(_crosshairIcon);

        _crosshairTitle = new Label
        {
            Name = "Title",
            Text = "Brick Wall (Block)",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _crosshairTopRow.AddChild(_crosshairTitle);

        _crosshairSubtitle = new Label
        {
            Name = "Subtitle",
            Text = "Wall · 32u",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _crosshairTopRow.AddChild(_crosshairSubtitle);

        _refusalBadge = new PanelContainer
        {
            Name = "RefusalBadge",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        chRows.AddChild(_refusalBadge);

        _refusalLabel = new Label
        {
            Name = "RefusalLabel",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _refusalBadge.AddChild(_refusalLabel);

        _crosshairHint = new Label
        {
            Name = "Hint",
            Text = "LMB Break · RMB Place · Hold RMB Fill",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        chRows.AddChild(_crosshairHint);

        // ---- 4. Bottom-center Shape Strip + 9-Slot Hotbar ----
        _bottomDockAnchor = new CenterContainer
        {
            Name = "BlocksBottomDock",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            GrowHorizontal = GrowDirection.Both,
            GrowVertical = GrowDirection.Begin,
        };
        AddChild(_bottomDockAnchor);

        _bottomDockStack = new VBoxContainer
        {
            Name = "DockStack",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _bottomDockAnchor.AddChild(_bottomDockStack);

        // Shape strip panel (above hotbar)
        _shapeStripPanel = new PanelContainer
        {
            Name = "ShapeStripPanel",
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _bottomDockStack.AddChild(_shapeStripPanel);

        _shapeStripRow = new HBoxContainer
        {
            Name = "ShapeStripRow",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _shapeStripPanel.AddChild(_shapeStripRow);

        _activeItemLabel = new Label
        {
            Name = "ActiveItemName",
            Text = "Brick Wall",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _shapeStripRow.AddChild(_activeItemLabel);

        for (int i = 0; i < BlockBuildToolState.Shapes.Count; i++)
        {
            BlockShape shape = BlockBuildToolState.Shapes[i];
            var btn = new EditorHudButton(shape.ToString(), compact: true);
            btn.Pressed += () => CommandSink?.Invoke($"editor_block_shape {shape.ToString().ToLowerInvariant()}");
            _shapeButtons[i] = btn;
            _shapeStripRow.AddChild(btn);
        }

        _rotChip = new EditorHudChip("R 0°", EditorTone.Neutral, EditorIconId.ModeRotate, onClick: () => CommandSink?.Invoke("editor_block_rotate"));
        _shapeStripRow.AddChild(_rotChip);

        _fillModeChip = new EditorHudChip("Solid", EditorTone.Info, onClick: () => CommandSink?.Invoke("editor_block_fillmode next"));
        _shapeStripRow.AddChild(_fillModeChip);

        _blockSizeChip = new EditorHudChip("32u", EditorTone.Neutral, EditorIconId.ActionGrid, onClick: CycleBlockSize);
        _shapeStripRow.AddChild(_blockSizeChip);

        _convertBtn = new EditorHudButton("Convert to Brushes", EditorIconId.ToolBrush, compact: true);
        _convertBtn.Pressed += () => CommandSink?.Invoke("editor_block_convert");
        _shapeStripRow.AddChild(_convertBtn);

        // 9-slot Hotbar panel
        _hotbarPanel = new PanelContainer
        {
            Name = "HotbarPanel",
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _bottomDockStack.AddChild(_hotbarPanel);

        _hotbarRow = new HBoxContainer
        {
            Name = "HotbarRow",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hotbarPanel.AddChild(_hotbarRow);

        for (int i = 0; i < BlockBuildToolState.HotbarSlotCount; i++)
        {
            int slotIndex = i;
            var view = new HotbarSlotView(slotIndex + 1, () => CommandSink?.Invoke($"editor_block_slot {slotIndex + 1}"));
            _slotViews[i] = view;
            _hotbarRow.AddChild(view);
        }

        // ---- 5. Bottom-left compact Key Hint Bar ----
        _hintBarPanel = new PanelContainer
        {
            Name = "BlocksKeyHintBar",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            GrowVertical = GrowDirection.Begin,
        };
        AddChild(_hintBarPanel);

        _hintBarLabel = new Label
        {
            Name = "HintText",
            Text = "LMB Break · RMB Place · Hold RMB Fill · Wheel Fill Mode · R Turn · E Palette · F Fly · Z Undo",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _hintBarPanel.AddChild(_hintBarLabel);

        ApplyScaleAndChrome();
    }

    /// <summary>Console command sink routed from <see cref="EditorHudShell"/>.</summary>
    public Action<string>? CommandSink { get; set; }

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        ApplyScaleAndChrome();
    }

    public void RefreshChrome() => ApplyScaleAndChrome();

    public void SetInteractive(bool interactive)
    {
        _interactive = interactive;
        MouseFilterEnum filter = interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        _onwardCard.MouseFilter = filter;
        _shapeStripPanel.MouseFilter = filter;
        _hotbarPanel.MouseFilter = filter;
        _decorateBtn.MouseFilter = filter;
        _playBtn.MouseFilter = filter;
        _convertBtn.MouseFilter = filter;
        for (int i = 0; i < _shapeButtons.Length; i++)
            _shapeButtons[i].MouseFilter = filter;
        for (int i = 0; i < _slotViews.Length; i++)
            _slotViews[i].SetInteractive(interactive);
    }

    public bool IsPointOverInteractiveChrome(Vector2 screenPos)
    {
        if (!IsVisibleInTree())
            return false;
        return (_onwardCard.Visible && _onwardCard.GetGlobalRect().HasPoint(screenPos))
            || (_shapeStripPanel.Visible && _shapeStripPanel.GetGlobalRect().HasPoint(screenPos))
            || (_hotbarPanel.Visible && _hotbarPanel.GetGlobalRect().HasPoint(screenPos))
            || (_sizeTopChip.Visible && _sizeTopChip.GetGlobalRect().HasPoint(screenPos))
            || (_flyTopChip.Visible && _flyTopChip.GetGlobalRect().HasPoint(screenPos));
    }

    /// <summary>Change-gated sync from live Blocks state, document block metrics, aim readout, and camera facing.</summary>
    public void Sync(
        BlockBuildToolState state,
        BlocksAimResult aim,
        int blockSize,
        int totalBlockCount,
        int reachBlocks,
        string facingCardinal,
        bool hideCrosshair)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(aim);

        if (blockSize != _lastBlockSize)
        {
            _lastBlockSize = blockSize;
            string s = $"{blockSize.ToString(CultureInfo.InvariantCulture)}u";
            _sizeTopChip.SetText($"Block size {s}");
            _blockSizeChip.SetText(s);
        }

        if (totalBlockCount != _lastBlockCount)
        {
            _lastBlockCount = totalBlockCount;
            _blockCountLabel.Text = totalBlockCount == 1
                ? "1 block"
                : $"{totalBlockCount.ToString("N0", CultureInfo.InvariantCulture)} blocks";
        }

        if (reachBlocks != _lastReachBlocks)
        {
            _lastReachBlocks = reachBlocks;
            _reachTopChip.SetText($"Reach {reachBlocks.ToString(CultureInfo.InvariantCulture)} blocks");
        }

        if (!string.Equals(facingCardinal, _lastFacing, StringComparison.Ordinal))
        {
            _lastFacing = facingCardinal;
            _facingTopChip.SetText($"Facing {facingCardinal}");
        }

        if (state.IsFlying != _lastIsFlying)
        {
            _lastIsFlying = state.IsFlying;
            _flyTopChip.SetText(state.IsFlying ? "Flying [F]" : "Walking [F]");
            _flyTopChip.SetTone(state.IsFlying ? EditorTone.Accent : EditorTone.Info, filled: state.IsFlying);
        }

        if (state.StateVersion != _lastStateVersion || aim.IsDragActive != _lastDragActive)
        {
            _lastStateVersion = state.StateVersion;
            _lastDragActive = aim.IsDragActive;

            BlocksHotbarSlot active = state.ActiveSlot;
            _activeItemLabel.Text = active.DisplayName;

            bool isMat = active.Kind == BlocksSlotKind.Material;
            for (int i = 0; i < _shapeButtons.Length; i++)
            {
                _shapeButtons[i].Visible = isMat;
                _shapeButtons[i].IsActive = isMat && BlockBuildToolState.Shapes[i] == state.ActiveShape;
            }

            string rotText = $"R {BlockBuildToolState.FormatRotationDegrees(state.ActiveRotation)}";
            if (isMat && state.ActiveShape == BlockShape.Slab && (state.ActiveFlags & BlockCell.FlagTopHalf) != 0)
                rotText += " Top";
            _rotChip.SetText(rotText);

            _fillModeChip.SetText(state.ActiveFillMode.ToString());
            _fillModeChip.SetTone(
                aim.IsDragActive && aim.DragMode == BlocksDragMode.PlaceFill ? EditorTone.Accent : EditorTone.Info,
                filled: aim.IsDragActive && aim.DragMode == BlocksDragMode.PlaceFill);

            for (int i = 0; i < _slotViews.Length; i++)
            {
                bool isSelected = i == state.ActiveSlotIndex;
                _slotViews[i].Sync(state.Hotbar[i], state.ActiveShape, state.ActiveFlags, isSelected);
            }
        }

        _crosshairAnchor.Visible = !hideCrosshair;
        if (!hideCrosshair && !Equals(aim.Readout, _lastReadout))
        {
            _lastReadout = aim.Readout;
            ApplyReadout(aim.Readout);
        }
    }

    private void ApplyReadout(BlocksAimReadout r)
    {
        _crosshairTitle.Text = r.Title;
        _crosshairSubtitle.Text = r.Subtitle;
        _crosshairSubtitle.Visible = !string.IsNullOrEmpty(r.Subtitle);
        _crosshairHint.Text = r.HintLine;

        EditorTone tone = EditorHudPalette.FromStatusTone(r.Tone);
        Color accent = EditorHudPalette.ForTone(tone);
        _crosshairIcon.IconColor = accent;
        _crosshairIcon.IconId = r.HasRefusal
            ? (tone == EditorTone.Bad ? EditorIconId.StatusError : EditorIconId.StatusWarning)
            : EditorIconId.WorkspaceBlocks;

        bool showRefusal = r.HasRefusal && !string.IsNullOrWhiteSpace(r.RefusalText);
        _refusalBadge.Visible = showRefusal;
        if (showRefusal)
        {
            _refusalLabel.Text = r.RefusalText!;
            Color badgeColor = tone == EditorTone.Warn ? EditorHudPalette.Warn : EditorHudPalette.Bad;
            _refusalBadge.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeChipBox(badgeColor, _hudScale, filled: true));
            _refusalLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        }

        StyleBoxFlat cardBox = EditorHudStyle.MakePanelBox(_hudScale, raised: true, padH: 10f, padV: 6f);
        cardBox.BorderColor = showRefusal
            ? (tone == EditorTone.Warn ? EditorHudPalette.Warn : EditorHudPalette.Bad)
            : (tone == EditorTone.Accent ? EditorHudPalette.Accent : EditorHudPalette.BorderBright);
        _crosshairCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, cardBox);
    }

    private void CycleBlockSize()
    {
        int next = _lastBlockSize switch
        {
            16 => 32,
            32 => 64,
            _ => 16,
        };
        CommandSink?.Invoke($"editor_block_size {next.ToString(CultureInfo.InvariantCulture)}");
    }

    private void ApplyScaleAndChrome()
    {
        int topPad = EditorHudStyle.Px(EditorTopBar.BaseHeight + 8f, _hudScale);
        int sidePad = EditorHudStyle.Px(12f, _hudScale);
        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, _hudScale);
        int capPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale);
        int keyPx = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, _hudScale);

        _topLeftPills.OffsetLeft = sidePad;
        _topLeftPills.OffsetTop = topPad;
        _topLeftPills.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6f, _hudScale));
        _sizeTopChip.HudScale = _hudScale;
        _facingTopChip.HudScale = _hudScale;
        _flyTopChip.HudScale = _hudScale;
        _reachTopChip.HudScale = _hudScale;

        _onwardCard.OffsetRight = -sidePad;
        _onwardCard.OffsetTop = topPad;
        _onwardCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(_hudScale, raised: false, padH: 10f, padV: 7f));
        _blockCountLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(14f, _hudScale));
        _blockCountLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _blockCountLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        _onwardSubLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _onwardSubLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _decorateBtn.HudScale = _hudScale;
        _playBtn.HudScale = _hudScale;

        int chGap = EditorHudStyle.Px(26f, _hudScale);
        _crosshairAnchor.OffsetTop = chGap;
        _crosshairAnchor.OffsetBottom = chGap;
        _crosshairTopRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6f, _hudScale));
        _crosshairIcon.IconSize = EditorHudStyle.Px(13f, _hudScale);
        _crosshairTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, bodyPx);
        _crosshairTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } b2)
            _crosshairTitle.AddThemeFontOverride(EditorHudStyle.PropFont, b2);
        _crosshairSubtitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, capPx);
        _crosshairSubtitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _crosshairHint.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _crosshairHint.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _refusalLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, capPx);

        // Bottom dock raised cleanly above EditorStatusBar + compact hint line
        int bottomOffset = EditorHudStyle.Px(EditorStatusBar.BaseHeight + 34f, _hudScale);
        _bottomDockAnchor.OffsetTop = -bottomOffset;
        _bottomDockAnchor.OffsetBottom = -bottomOffset;
        _bottomDockStack.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5f, _hudScale));

        _shapeStripPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(_hudScale, raised: false, padH: 8f, padV: 4f));
        _shapeStripRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5f, _hudScale));
        _activeItemLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, capPx);
        _activeItemLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } b3)
            _activeItemLabel.AddThemeFontOverride(EditorHudStyle.PropFont, b3);
        for (int i = 0; i < _shapeButtons.Length; i++)
            _shapeButtons[i].HudScale = _hudScale;
        _rotChip.HudScale = _hudScale;
        _fillModeChip.HudScale = _hudScale;
        _blockSizeChip.HudScale = _hudScale;
        _convertBtn.HudScale = _hudScale;

        _hotbarPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(_hudScale, raised: true, padH: 6f, padV: 6f));
        _hotbarRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5f, _hudScale));
        for (int i = 0; i < _slotViews.Length; i++)
            _slotViews[i].ApplyHudScale(_hudScale);

        int hintBottom = EditorHudStyle.Px(EditorStatusBar.BaseHeight + 6f, _hudScale);
        _hintBarPanel.OffsetLeft = sidePad;
        _hintBarPanel.OffsetTop = -hintBottom;
        _hintBarPanel.OffsetBottom = -hintBottom;
        _hintBarPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(_hudScale, raised: false, padH: 8f, padV: 3f));
        _hintBarLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _hintBarLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
    }

    private sealed partial class HotbarSlotView : PanelContainer
    {
        private readonly int _slotNumber;
        private readonly Action _onClick;
        private readonly Label _keyLabel;
        private readonly EditorBlockIconTile _icon;
        private readonly Label _tagLabel;
        private bool _active;
        private float _scale = 1f;
        private bool _interactive;

        public HotbarSlotView(int slotNumber, Action onClick)
        {
            _slotNumber = slotNumber;
            _onClick = onClick;
            Name = $"HotbarSlot{slotNumber}";
            MouseFilter = MouseFilterEnum.Ignore;
            MouseDefaultCursorShape = CursorShape.PointingHand;

            var col = new VBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            col.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 1);
            AddChild(col);

            _keyLabel = new Label
            {
                Text = slotNumber.ToString(CultureInfo.InvariantCulture),
                HorizontalAlignment = HorizontalAlignment.Left,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            col.AddChild(_keyLabel);

            var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
            col.AddChild(center);

            _icon = new EditorBlockIconTile { TileSize = 32f };
            center.AddChild(_icon);

            _tagLabel = new Label
            {
                Text = "WALL",
                HorizontalAlignment = HorizontalAlignment.Center,
                ClipText = true,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            col.AddChild(_tagLabel);

            ApplyChrome();
        }

        public void SetInteractive(bool interactive)
        {
            _interactive = interactive;
            MouseFilter = interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        }

        public void Sync(BlocksHotbarSlot slot, BlockShape activeShape, byte activeFlags, bool active)
        {
            _icon.SetSlot(slot, activeShape, activeFlags);
            _tagLabel.Text = slot.Kind switch
            {
                BlocksSlotKind.Material => slot.Meaning.ToString().ToUpperInvariant(),
                BlocksSlotKind.GameplayPiece => ShortGameplayTag(slot.ItemId),
                BlocksSlotKind.SavedBuild => "BUILD",
                _ => string.Empty,
            };
            TooltipText = $"{_slotNumber}: {slot.DisplayName}";

            if (_active != active)
            {
                _active = active;
                ApplyChrome();
            }
        }

        public void ApplyHudScale(float scale)
        {
            _scale = EditorHudStyle.ClampScale(scale);
            ApplyChrome();
        }

        public override void _GuiInput(InputEvent @event)
        {
            if (_interactive && @event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
            {
                AcceptEvent();
                _onClick();
            }
        }

        private void ApplyChrome()
        {
            int sz = EditorHudStyle.Px(54f, _scale);
            CustomMinimumSize = new Vector2(sz, sz);
            _icon.TileSize = EditorHudStyle.Px(28f, _scale);

            var box = new StyleBoxFlat
            {
                BgColor = _active ? EditorHudPalette.AccentSoft : EditorHudPalette.KeyBg,
                BorderColor = _active ? EditorHudPalette.Accent : EditorHudPalette.BorderBright,
                AntiAliasing = true,
                ContentMarginLeft = EditorHudStyle.Px(4f, _scale),
                ContentMarginRight = EditorHudStyle.Px(4f, _scale),
                ContentMarginTop = EditorHudStyle.Px(2f, _scale),
                ContentMarginBottom = EditorHudStyle.Px(2f, _scale),
            };
            box.SetBorderWidthAll(_active ? 2 : 1);
            box.SetCornerRadiusAll(EditorHudStyle.Px(5f, _scale));
            AddThemeStyleboxOverride(EditorHudStyle.PropPanel, box);

            int keyPx = Math.Max(9, EditorHudStyle.Px(10f, _scale));
            _keyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
            _keyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, _active ? EditorHudPalette.Accent : EditorHudPalette.DimText);

            int tagPx = Math.Max(8, EditorHudStyle.Px(9f, _scale));
            _tagLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, tagPx);
            _tagLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, _active ? EditorHudPalette.Bright : EditorHudPalette.DimText);
        }

        private static string ShortGameplayTag(string id) => id switch
        {
            "spawn_dm" => "SPAWN",
            "spawn_red" => "RED",
            "spawn_blue" => "BLUE",
            "jump_pad" => "PAD",
            "teleporter" => "TELE",
            "item_armor" => "ARMOR",
            "item_mega" => "MEGA",
            "item_health" => "HP",
            "flag_red" => "RFLAG",
            "flag_blue" => "BFLAG",
            "light_point" => "LIGHT",
            "light_torch" => "TORCH",
            _ => "ITEM",
        };
    }
}
