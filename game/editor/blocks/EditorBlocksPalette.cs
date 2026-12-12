using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Editor.Blocks;

/// <summary>
/// K5 Block Palette modal toggled by <c>E</c> in the Blocks workspace (overhaul plan §8, mockup 6).
///
/// Features:
/// <list type="bullet">
///   <item>Live search box filtering materials, shapes, gameplay pieces, lights, and saved builds.</item>
///   <item>Five category tabs: <b>Materials</b>, <b>Shapes</b>, <b>Gameplay Pieces</b>, <b>Lights</b>, <b>Saved Builds</b>.</item>
///   <item>Click any tile to put it into the active hotbar slot (or set shape); hover any tile and press
///         <c>1</c>–<c>9</c> to assign it directly to that hotbar slot.</item>
///   <item>Right-hand detail inspector with large isometric preview, physical properties, and an explicit
///         <b>"Materials are meanings, not looks."</b> banner explaining how Phase 4 Decorate reads
///         <see cref="BlockMeaning"/> tags.</item>
///   <item>Saved Builds tab with <b>Save Selection as Build</b> name input + button and <b>Stamp Build</b>.</item>
/// </list>
/// Zero <c>_Process</c> overhead; completely event-driven.
/// </summary>
public sealed partial class EditorBlocksPalette : Control
{
    private static readonly Color ScrimColor = new(0.012f, 0.024f, 0.051f, 0.56f);
    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    private readonly PanelContainer _modal;
    private readonly HBoxContainer _tabRow;
    private readonly EditorHudButton[] _tabButtons = new EditorHudButton[5];
    private readonly LineEdit _searchInput;
    private readonly EditorHudButton _closeButton;

    private readonly HBoxContainer _savedBuildToolbar;
    private readonly LineEdit _saveNameInput;
    private readonly EditorHudButton _saveBuildButton;

    private readonly ScrollContainer _gridScroll;
    private readonly GridContainer _tileGrid;
    private readonly Label _emptyLabel;

    // Right-hand inspector + "Materials are meanings" explainer banner
    private readonly PanelContainer _detailPanel;
    private readonly EditorBlockIconTile _detailPreview;
    private readonly Label _detailTitle;
    private readonly Label _detailDesc;
    private readonly Label _detailProps;
    private readonly PanelContainer _meaningsBanner;
    private readonly Label _meaningsBannerTitle;
    private readonly Label _meaningsBannerBody;
    private readonly Label _controlsLegend;
    private readonly EditorHudButton _assignActiveBtn;

    private readonly List<PaletteTileButton> _tileButtons = new();

    private BlockBuildToolState? _state;
    private float _hudScale = 1f;
    private BlocksHotbarSlot? _hoveredSlot;
    private BlocksHotbarSlot? _selectedPreviewSlot;
    private BlockShape? _selectedPreviewShape;

    public EditorBlocksPalette()
    {
        Name = "EditorBlocksPalette";
        Visible = false;
        MouseFilter = MouseFilterEnum.Stop;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var center = new CenterContainer
        {
            Name = "PaletteCenter",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
        };
        AddChild(center);

        _modal = new PanelContainer
        {
            Name = "PaletteModal",
            MouseFilter = MouseFilterEnum.Stop,
            ClipContents = true,
        };
        center.AddChild(_modal);
        Resized += FitModalToViewport;

        var outer = new VBoxContainer { Name = "Outer", MouseFilter = MouseFilterEnum.Ignore };
        outer.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 8);
        _modal.AddChild(outer);

        // ---- Header: Category Tabs + Search + Close ----
        var headerRow = new HBoxContainer { Name = "HeaderRow", MouseFilter = MouseFilterEnum.Ignore };
        headerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 8);
        outer.AddChild(headerRow);

        _tabRow = new HBoxContainer { Name = "Tabs", MouseFilter = MouseFilterEnum.Ignore };
        _tabRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 4);
        headerRow.AddChild(_tabRow);

        (BlocksPaletteTab Tab, string Label)[] tabs =
        {
            (BlocksPaletteTab.Materials, "Materials"),
            (BlocksPaletteTab.Shapes, "Shapes"),
            (BlocksPaletteTab.GameplayPieces, "Gameplay Pieces"),
            (BlocksPaletteTab.Lights, "Lights"),
            (BlocksPaletteTab.SavedBuilds, "Saved Builds"),
        };
        for (int i = 0; i < tabs.Length; i++)
        {
            BlocksPaletteTab tab = tabs[i].Tab;
            var btn = new EditorHudButton(tabs[i].Label, compact: true)
            {
                Role = EditorButtonRole.UnderlineTab,
            };
            btn.Pressed += () => SelectTab(tab);
            _tabButtons[i] = btn;
            _tabRow.AddChild(btn);
        }

        _searchInput = new LineEdit
        {
            Name = "PaletteSearch",
            PlaceholderText = "Search blocks and pieces…",
            ClearButtonEnabled = true,
            CaretBlink = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _searchInput.TextChanged += OnSearchChanged;
        headerRow.AddChild(_searchInput);

        _closeButton = new EditorHudButton("Close", EditorIconId.Close, "E", compact: true)
        {
            Role = EditorButtonRole.Ghost,
        };
        _closeButton.Pressed += Close;
        headerRow.AddChild(_closeButton);

        outer.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });

        // ---- Main Split: Left Tile Grid + Right Detail / Meanings Banner ----
        var mainSplit = new HBoxContainer
        {
            Name = "MainSplit",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        mainSplit.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 12);
        outer.AddChild(mainSplit);

        var leftCol = new VBoxContainer
        {
            Name = "LeftCol",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        leftCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 6);
        mainSplit.AddChild(leftCol);

        // Saved Builds action bar (visible on Saved Builds tab)
        _savedBuildToolbar = new HBoxContainer
        {
            Name = "SavedBuildToolbar",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _savedBuildToolbar.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 6);
        leftCol.AddChild(_savedBuildToolbar);

        _saveNameInput = new LineEdit
        {
            Name = "SaveBuildName",
            PlaceholderText = "New build name (e.g. Watchtower)…",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _savedBuildToolbar.AddChild(_saveNameInput);

        _saveBuildButton = new EditorHudButton("Save Selection as Build", EditorIconId.ActionSave, compact: true)
        {
            IsActive = true,
        };
        _saveBuildButton.Pressed += OnSaveBuildPressed;
        _savedBuildToolbar.AddChild(_saveBuildButton);

        _gridScroll = new ScrollContainer
        {
            Name = "TileScroll",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        leftCol.AddChild(_gridScroll);

        var gridStack = new VBoxContainer
        {
            Name = "GridStack",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _gridScroll.AddChild(gridStack);

        _tileGrid = new GridContainer
        {
            Name = "TileGrid",
            Columns = 5,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        gridStack.AddChild(_tileGrid);

        _emptyLabel = new Label
        {
            Name = "EmptyLabel",
            Text = "No matching items.",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        gridStack.AddChild(_emptyLabel);

        // ---- Right Detail & "Materials are meanings" panel ----
        _detailPanel = new PanelContainer
        {
            Name = "DetailPanel",
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Stop,
        };
        mainSplit.AddChild(_detailPanel);

        var detailCol = new VBoxContainer { Name = "DetailCol", MouseFilter = MouseFilterEnum.Ignore };
        detailCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 8);
        _detailPanel.AddChild(detailCol);

        var previewBox = new PanelContainer { Name = "DetailPreviewWell", MouseFilter = MouseFilterEnum.Ignore };
        detailCol.AddChild(previewBox);

        var previewCenter = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        previewBox.AddChild(previewCenter);

        _detailPreview = new EditorBlockIconTile { TileSize = 80f };
        previewCenter.AddChild(_detailPreview);

        _detailTitle = new Label { Name = "DetailTitle", Text = "Brick Wall", MouseFilter = MouseFilterEnum.Ignore };
        detailCol.AddChild(_detailTitle);

        _detailDesc = new Label
        {
            Name = "DetailDesc",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        detailCol.AddChild(_detailDesc);

        _detailProps = new Label
        {
            Name = "DetailProps",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        detailCol.AddChild(_detailProps);

        _assignActiveBtn = new EditorHudButton("Put in Active Slot", EditorIconId.StatusOk, compact: true)
        {
            Role = EditorButtonRole.Primary,
        };
        _assignActiveBtn.Pressed += OnAssignActiveClicked;
        detailCol.AddChild(_assignActiveBtn);

        // Explicit "Materials are meanings" explainer banner (Mockup 6)
        _meaningsBanner = new PanelContainer { Name = "MeaningsBanner", MouseFilter = MouseFilterEnum.Ignore };
        detailCol.AddChild(_meaningsBanner);

        var bannerCol = new VBoxContainer { Name = "BannerCol", MouseFilter = MouseFilterEnum.Ignore };
        bannerCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 3);
        _meaningsBanner.AddChild(bannerCol);

        _meaningsBannerTitle = new Label
        {
            Name = "BannerTitle",
            Text = "Materials are meanings, not looks.",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        bannerCol.AddChild(_meaningsBannerTitle);

        _meaningsBannerBody = new Label
        {
            Name = "BannerBody",
            Text = "\"Brick\" says this is a wall, \"Floor\" says walkable deck, \"Window\" says put a window here, \"Lamp\" says place a light, and \"Frame\" says structural beam. Phase 4 Decorate reads those meanings directly to dress your map in any style.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        bannerCol.AddChild(_meaningsBannerBody);

        _controlsLegend = new Label
        {
            Name = "ControlsLegend",
            Text = "Click tile: assign to active slot · Hover + 1–9: assign slot · E / Esc: back to building",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        detailCol.AddChild(_controlsLegend);

        ApplyScaleAndChrome();
    }

    public bool IsOpen => Visible;

    public bool HasTextInputFocus
        => Visible && (_searchInput.HasFocus() || _saveNameInput.HasFocus());

    /// <summary>Console command sink routed from <see cref="EditorHudShell"/>.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Raised whenever the palette opens or closes.</summary>
    public event Action<bool>? OpenChanged;

    public override void _Ready()
    {
        base._Ready();
        FitModalToViewport();
    }

    public override void _Draw()
    {
        if (Visible)
            DrawRect(new Rect2(Vector2.Zero, Size), ScrimColor);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (!Visible)
            return;

        if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } mb)
        {
            if (!_modal.GetGlobalRect().HasPoint(mb.GlobalPosition))
            {
                AcceptEvent();
                Close();
            }
        }
    }

    /// <summary>Open the palette bound to <paramref name="state"/>.</summary>
    public void Open(BlockBuildToolState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state = state;
        _state.PaletteOpen = true;
        Visible = true;
        _hoveredSlot = null;
        _searchInput.Text = _state.PaletteSearchQuery;
        FitModalToViewport();
        RebuildTiles();
        UpdateDetailFromCurrentSelection();
        QueueRedraw();
        OpenChanged?.Invoke(true);
    }

    /// <summary>Close the palette and return to building.</summary>
    public void Close()
    {
        if (!Visible)
            return;
        Visible = false;
        if (_state is not null)
            _state.PaletteOpen = false;
        _hoveredSlot = null;
        if (_searchInput.HasFocus())
            _searchInput.ReleaseFocus();
        if (_saveNameInput.HasFocus())
            _saveNameInput.ReleaseFocus();
        OpenChanged?.Invoke(false);
    }

    /// <summary>Toggle the palette open or closed.</summary>
    public void Toggle(BlockBuildToolState state)
    {
        if (Visible)
            Close();
        else
            Open(state);
    }

    /// <summary>
    /// Handle key presses while the palette is open: <c>1</c>–<c>9</c> assigns the hovered/selected tile to
    /// that hotbar slot, <c>E</c> closes when search/save inputs are unfocused.
    /// </summary>
    public bool HandleKey(InputEventKey key)
    {
        if (!Visible || !key.Pressed || key.Echo || _state is null)
            return false;

        if (HasTextInputFocus)
            return false;

        int digit = DigitFromKey(key.Keycode);
        if (digit is >= 1 and <= 9)
        {
            BlocksHotbarSlot? target = _hoveredSlot ?? _selectedPreviewSlot;
            if (target is not null)
            {
                _state.AssignSlot(digit - 1, target);
                _state.SelectSlot(digit - 1);
                return true;
            }
        }

        if (key.Keycode == Key.E && !key.CtrlPressed && !key.AltPressed)
        {
            Close();
            return true;
        }

        return false;
    }

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;
        _hudScale = clamped;
        ApplyScaleAndChrome();
    }

    public void RefreshChrome() => ApplyScaleAndChrome();

    /// <summary>Rebuild tile list if saved builds or state changed while open.</summary>
    public void RefreshIfOpen(BlockBuildToolState state)
    {
        _state = state;
        if (Visible)
            RebuildTiles();
    }

    private void SelectTab(BlocksPaletteTab tab)
    {
        if (_state is null)
            return;
        _state.ActivePaletteTab = tab;
        _hoveredSlot = null;
        RebuildTiles();
        UpdateDetailFromCurrentSelection();
    }

    private void OnSearchChanged(string text)
    {
        if (_state is null)
            return;
        _state.PaletteSearchQuery = text ?? string.Empty;
        RebuildTiles();
    }

    private void OnSaveBuildPressed()
    {
        string raw = _saveNameInput.Text?.Trim() ?? string.Empty;
        string name = raw.Length > 0 ? raw : "custom_build";
        string safeName = name.Replace("\"", "", StringComparison.Ordinal).Replace(";", "", StringComparison.Ordinal);
        CommandSink?.Invoke($"editor_block_save_build \"{safeName}\"");
        _saveNameInput.Text = string.Empty;
        if (_state is not null)
            RebuildTiles();
    }

    private void OnAssignActiveClicked()
    {
        if (_state is null)
            return;

        if (_selectedPreviewShape.HasValue && _state.ActivePaletteTab == BlocksPaletteTab.Shapes)
        {
            _state.SetShape(_selectedPreviewShape.Value);
            Close();
            return;
        }

        if (_selectedPreviewSlot is not null)
        {
            _state.AssignSlot(_state.ActiveSlotIndex, _selectedPreviewSlot);
            Close();
        }
    }

    private void RebuildTiles()
    {
        if (_state is null)
            return;

        for (int i = 0; i < _tabButtons.Length; i++)
            _tabButtons[i].IsActive = (int)_state.ActivePaletteTab == i;

        _savedBuildToolbar.Visible = _state.ActivePaletteTab == BlocksPaletteTab.SavedBuilds;

        for (int i = 0; i < _tileButtons.Count; i++)
        {
            PaletteTileButton btn = _tileButtons[i];
            if (btn.GetParent() == _tileGrid)
                _tileGrid.RemoveChild(btn);
            btn.QueueFree();
        }
        _tileButtons.Clear();

        string query = _state.PaletteSearchQuery;
        switch (_state.ActivePaletteTab)
        {
            case BlocksPaletteTab.Materials:
            {
                IReadOnlyList<BlockMaterialDef> mats = BlockBuildToolState.SearchMaterials(query);
                for (int i = 0; i < mats.Count; i++)
                {
                    BlockMaterialDef def = mats[i];
                    BlocksHotbarSlot slot = BlocksHotbarSlot.ForMaterial(def);
                    bool active = _state.ActiveSlot.Kind == BlocksSlotKind.Material
                        && string.Equals(_state.ActiveSlot.ItemId, def.Id, StringComparison.OrdinalIgnoreCase);
                    AddTile(
                        title: def.DisplayName,
                        tag: def.Meaning.ToString(),
                        slot: slot,
                        shape: _state.ActiveShape,
                        active: active,
                        onHover: () => PreviewMaterial(def, slot),
                        onClick: () =>
                        {
                            _state.AssignSlot(_state.ActiveSlotIndex, slot);
                            PreviewMaterial(def, slot);
                            Close();
                        });
                }
                break;
            }

            case BlocksPaletteTab.Shapes:
            {
                BlockMaterialDef activeMat = _state.ActiveSlot.Kind == BlocksSlotKind.Material
                    ? BlockMaterialCatalog.Resolve(_state.ActiveSlot.ItemId)
                    : BlockMaterialCatalog.Resolve(BlockMaterialCatalog.DefaultMaterialId);
                BlocksHotbarSlot matSlot = BlocksHotbarSlot.ForMaterial(activeMat);

                for (int i = 0; i < BlockBuildToolState.Shapes.Count; i++)
                {
                    BlockShape shape = BlockBuildToolState.Shapes[i];
                    string shapeName = shape.ToString();
                    if (!string.IsNullOrWhiteSpace(query)
                        && !shapeName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    bool active = _state.ActiveShape == shape;
                    AddTile(
                        title: shapeName,
                        tag: shape == BlockShape.Slab ? "Half height" : "3D Shape",
                        slot: matSlot,
                        shape: shape,
                        active: active,
                        onHover: () => PreviewShape(activeMat, shape),
                        onClick: () =>
                        {
                            _state.SetShape(shape);
                            PreviewShape(activeMat, shape);
                            Close();
                        });
                }
                break;
            }

            case BlocksPaletteTab.GameplayPieces:
            {
                IReadOnlyList<BlocksGameplayPiece> pieces = BlockBuildToolState.SearchGameplayPieces(query, lightsOnly: false);
                for (int i = 0; i < pieces.Count; i++)
                {
                    BlocksGameplayPiece piece = pieces[i];
                    BlocksHotbarSlot slot = BlocksHotbarSlot.ForGameplay(piece);
                    bool active = _state.ActiveSlot.Kind == BlocksSlotKind.GameplayPiece
                        && string.Equals(_state.ActiveSlot.ItemId, piece.Id, StringComparison.OrdinalIgnoreCase);
                    AddTile(
                        title: piece.DisplayName,
                        tag: piece.Category.ToString(),
                        slot: slot,
                        shape: BlockShape.Block,
                        active: active,
                        onHover: () => PreviewGameplay(piece, slot),
                        onClick: () =>
                        {
                            _state.AssignSlot(_state.ActiveSlotIndex, slot);
                            PreviewGameplay(piece, slot);
                            Close();
                        });
                }
                break;
            }

            case BlocksPaletteTab.Lights:
            {
                // Include emissive Lamp material + K6 Light gameplay pieces on the Lights tab.
                BlockMaterialDef lampDef = BlockMaterialCatalog.Resolve("lamp");
                if (string.IsNullOrWhiteSpace(query)
                    || lampDef.DisplayName.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)
                    || "lamp light emissive".Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    BlocksHotbarSlot lampSlot = BlocksHotbarSlot.ForMaterial(lampDef);
                    AddTile(
                        title: lampDef.DisplayName,
                        tag: "Lamp Block",
                        slot: lampSlot,
                        shape: _state.ActiveShape,
                        active: _state.ActiveSlot.Kind == BlocksSlotKind.Material && _state.ActiveSlot.ItemId == lampDef.Id,
                        onHover: () => PreviewMaterial(lampDef, lampSlot),
                        onClick: () =>
                        {
                            _state.AssignSlot(_state.ActiveSlotIndex, lampSlot);
                            Close();
                        });
                }

                IReadOnlyList<BlocksGameplayPiece> lights = BlockBuildToolState.SearchGameplayPieces(query, lightsOnly: true);
                for (int i = 0; i < lights.Count; i++)
                {
                    BlocksGameplayPiece lightPiece = lights[i];
                    BlocksHotbarSlot slot = BlocksHotbarSlot.ForGameplay(lightPiece);
                    AddTile(
                        title: lightPiece.DisplayName,
                        tag: "Entity Light",
                        slot: slot,
                        shape: BlockShape.Block,
                        active: _state.ActiveSlot.Kind == BlocksSlotKind.GameplayPiece && _state.ActiveSlot.ItemId == lightPiece.Id,
                        onHover: () => PreviewGameplay(lightPiece, slot),
                        onClick: () =>
                        {
                            _state.AssignSlot(_state.ActiveSlotIndex, slot);
                            Close();
                        });
                }
                break;
            }

            case BlocksPaletteTab.SavedBuilds:
            {
                IReadOnlyList<VmapSavedBuild> builds = _state.SearchSavedBuilds(query);
                for (int i = 0; i < builds.Count; i++)
                {
                    VmapSavedBuild build = builds[i];
                    BlocksHotbarSlot slot = BlocksHotbarSlot.ForSavedBuild(build);
                    bool active = _state.ActiveSlot.Kind == BlocksSlotKind.SavedBuild
                        && string.Equals(_state.ActiveSlot.ItemId, build.Id, StringComparison.OrdinalIgnoreCase);
                    AddTile(
                        title: build.Name,
                        tag: $"{build.Size.X}×{build.Size.Y}×{build.Size.Z} ({build.Cells.Count})",
                        slot: slot,
                        shape: BlockShape.Block,
                        active: active,
                        onHover: () => PreviewBuild(build, slot),
                        onClick: () =>
                        {
                            _state.AssignSlot(_state.ActiveSlotIndex, slot);
                            PreviewBuild(build, slot);
                            Close();
                        });
                }
                break;
            }
        }

        _emptyLabel.Visible = _tileButtons.Count == 0;
    }

    private void AddTile(
        string title,
        string tag,
        BlocksHotbarSlot slot,
        BlockShape shape,
        bool active,
        Action onHover,
        Action onClick)
    {
        var btn = new PaletteTileButton(title, tag, slot, shape, active, _hudScale, onHover, onClick);
        _tileButtons.Add(btn);
        _tileGrid.AddChild(btn);
    }

    private void UpdateDetailFromCurrentSelection()
    {
        if (_state is null)
            return;

        BlocksHotbarSlot active = _state.ActiveSlot;
        switch (active.Kind)
        {
            case BlocksSlotKind.Material:
                PreviewMaterial(BlockMaterialCatalog.Resolve(active.ItemId), active);
                break;
            case BlocksSlotKind.GameplayPiece:
                if (EditorBlocksGameplay.TryGet(active.ItemId, out BlocksGameplayPiece? piece))
                    PreviewGameplay(piece, active);
                break;
            case BlocksSlotKind.SavedBuild:
                if (_state.FindSavedBuild(active.ItemId) is { } build)
                    PreviewBuild(build, active);
                break;
        }
    }

    private void PreviewMaterial(BlockMaterialDef def, BlocksHotbarSlot slot)
    {
        _hoveredSlot = slot;
        _selectedPreviewSlot = slot;
        _selectedPreviewShape = null;

        _detailPreview.SetMaterial(def, _state?.ActiveShape ?? BlockShape.Block, _state?.ActiveFlags ?? 0);
        _detailTitle.Text = def.DisplayName;
        _detailDesc.Text = BlockBuildToolState.MaterialNote(def);
        _detailProps.Text =
            $"Meaning: {def.Meaning}\n"
            + $"Solid: {(def.IsLiquid ? "No (Liquid)" : "Yes")}\n"
            + $"Lets light in: {(def.IsTranslucent ? "Yes" : "No")}\n"
            + $"When decorated: {BlockBuildToolState.DecoratedAsDescription(def.Meaning)}";
        _assignActiveBtn.SetLabel("Put in Active Slot");
    }

    private void PreviewShape(BlockMaterialDef def, BlockShape shape)
    {
        _hoveredSlot = null;
        _selectedPreviewSlot = null;
        _selectedPreviewShape = shape;

        _detailPreview.SetMaterial(def, shape, _state?.ActiveFlags ?? 0);
        _detailTitle.Text = shape.ToString();
        _detailDesc.Text = shape switch
        {
            BlockShape.Slab => "Half-height walkable horizontal slab. Press Shift+R to flip top/bottom half.",
            BlockShape.Ramp => "Smooth 45° walkable sloped wedge. Press R to rotate facing.",
            BlockShape.Stairs => "4-step walkable staircase (<=16u risers even at 64u block size). Press R to rotate.",
            BlockShape.Pillar => "Centered chamfered octagonal column with flush plinth and cap.",
            BlockShape.Arch => "Open doorway arch frame oriented along the active rotation axis.",
            _ => "Full cubic grid block — merges greedily into minimal faces.",
        };
        _detailProps.Text = "Every semantic material supports all 6 architectural shapes.";
        _assignActiveBtn.SetLabel($"Use {shape} Shape");
    }

    private void PreviewGameplay(BlocksGameplayPiece piece, BlocksHotbarSlot slot)
    {
        _hoveredSlot = slot;
        _selectedPreviewSlot = slot;
        _selectedPreviewShape = null;

        _detailPreview.SetGameplayPiece(piece);
        _detailTitle.Text = piece.DisplayName;
        _detailDesc.Text = piece.Description;
        string modeDesc = piece.PlacementMode switch
        {
            BlocksPlacementMode.TwoClickJumpPad => "Two-click: place pad, then aim landing spot (live arc preview)",
            BlocksPlacementMode.TwoClickTeleporter => "Two-click: place entrance pad, then linked destination",
            _ => "Single click: snapped cleanly to block grid",
        };
        _detailProps.Text =
            $"Entity class: {piece.ClassName}\n"
            + $"Category: {piece.Category}\n"
            + $"Placement: {modeDesc}\n"
            + "Ready immediately on F9 Playtest.";
        _assignActiveBtn.SetLabel("Put in Active Slot");
    }

    private void PreviewBuild(VmapSavedBuild build, BlocksHotbarSlot slot)
    {
        _hoveredSlot = slot;
        _selectedPreviewSlot = slot;
        _selectedPreviewShape = null;

        _detailPreview.SetSavedBuild(build);
        _detailTitle.Text = build.Name;
        _detailDesc.Text = build.IsBuiltIn
            ? "Built-in starter stamp. Press R while aiming to rotate 90° before stamping."
            : "Saved .vbuild stamp. Stamps atomically in one undo step.";
        string tagLine = build.Tags.Count > 0 ? string.Join(", ", build.Tags) : "none";
        _detailProps.Text =
            $"Size: {build.Summary}\n"
            + $"Authored grid: {build.BlockSize}u\n"
            + $"Tags: {tagLine}";
        _assignActiveBtn.SetLabel("Stamp Build");
    }

    private void FitModalToViewport()
    {
        Vector2 vp = Size.X > 100f && Size.Y > 100f
            ? Size
            : (IsInsideTree() && GetViewportRect().Size is { X: > 100f, Y: > 100f } vr ? vr : new Vector2(1280f, 720f));

        float topInset = EditorHudStyle.Px(EditorTopBar.BaseHeight + 10f, _hudScale);
        float bottomInset = EditorHudStyle.Px(EditorStatusBar.BaseHeight + 84f, _hudScale);
        if (_modal.GetParent() is Control center)
        {
            center.OffsetTop = topInset;
            center.OffsetBottom = -bottomInset;
        }

        float availW = MathF.Max(640f, vp.X - EditorHudStyle.Px(48f, _hudScale));
        float availH = MathF.Max(360f, vp.Y - topInset - bottomInset - EditorHudStyle.Px(16f, _hudScale));
        float targetW = MathF.Min(availW, EditorHudStyle.Px(1080f, _hudScale));
        float targetH = MathF.Min(availH, EditorHudStyle.Px(540f, _hudScale));
        _modal.CustomMinimumSize = new Vector2(targetW, targetH);
        _tileGrid.Columns = targetW >= EditorHudStyle.Px(980f, _hudScale) ? 6 : 5;
    }

    private void ApplyScaleAndChrome()
    {
        FitModalToViewport();
        _modal.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(_hudScale, raised: true, padH: 14f, padV: 12f));

        for (int i = 0; i < _tabButtons.Length; i++)
            _tabButtons[i].HudScale = _hudScale;
        _closeButton.HudScale = _hudScale;
        _saveBuildButton.HudScale = _hudScale;
        _assignActiveBtn.HudScale = _hudScale;

        int detailW = EditorHudStyle.Px(264f, _hudScale);
        _detailPanel.CustomMinimumSize = new Vector2(detailW, 0f);
        var detailBox = new StyleBoxFlat
        {
            BgColor = Colors.Transparent,
            BorderColor = EditorHudPalette.BorderSoft,
            BorderWidthLeft = 1,
            BorderWidthRight = 0,
            BorderWidthTop = 0,
            BorderWidthBottom = 0,
            ContentMarginLeft = EditorHudStyle.Px(14f, _hudScale),
            ContentMarginRight = EditorHudStyle.Px(2f, _hudScale),
            ContentMarginTop = 0,
            ContentMarginBottom = 0,
        };
        _detailPanel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, detailBox);

        if (_detailPreview.GetParent()?.GetParent() is PanelContainer previewWell)
        {
            previewWell.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(118f, _hudScale));
            previewWell.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeWellBox(_hudScale, padH: 8f, padV: 8f));
        }
        _detailPreview.TileSize = EditorHudStyle.Px(78f, _hudScale);

        int titlePx = EditorHudStyle.Px(16f, _hudScale);
        int bodyPx = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, _hudScale);
        int capPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale);
        int keyPx = EditorHudStyle.Px(EditorHudStyle.BaseSmallFontSize, _hudScale);

        _detailTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, titlePx);
        _detailTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
        {
            _detailTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
            _meaningsBannerTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        }

        _detailDesc.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, capPx);
        _detailDesc.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _detailProps.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _detailProps.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);

        // Clean inline explainer matching mockup 06 (subtle top/bottom hairlines, no heavy orange box).
        var bannerBox = new StyleBoxFlat
        {
            BgColor = Colors.Transparent,
            BorderColor = EditorHudPalette.BorderSoft,
            BorderWidthTop = 1,
            BorderWidthBottom = 1,
            BorderWidthLeft = 0,
            BorderWidthRight = 0,
            ContentMarginLeft = 0,
            ContentMarginRight = 0,
            ContentMarginTop = EditorHudStyle.Px(7f, _hudScale),
            ContentMarginBottom = EditorHudStyle.Px(7f, _hudScale),
        };
        _meaningsBanner.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, bannerBox);
        _meaningsBannerTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11.5f, _hudScale));
        _meaningsBannerTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
        _meaningsBannerBody.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _meaningsBannerBody.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        _controlsLegend.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _controlsLegend.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _emptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, bodyPx);
        _emptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        int sep = EditorHudStyle.Px(8f, _hudScale);
        _tileGrid.AddThemeConstantOverride(PropHSeparation, sep);
        _tileGrid.AddThemeConstantOverride(PropVSeparation, sep);

        for (int i = 0; i < _tileButtons.Count; i++)
            _tileButtons[i].ApplyHudScale(_hudScale);
    }

    private static int DigitFromKey(Key key) => key switch
    {
        Key.Key1 or Key.Kp1 => 1,
        Key.Key2 or Key.Kp2 => 2,
        Key.Key3 or Key.Kp3 => 3,
        Key.Key4 or Key.Kp4 => 4,
        Key.Key5 or Key.Kp5 => 5,
        Key.Key6 or Key.Kp6 => 6,
        Key.Key7 or Key.Kp7 => 7,
        Key.Key8 or Key.Kp8 => 8,
        Key.Key9 or Key.Kp9 => 9,
        _ => -1,
    };

    private sealed partial class PaletteTileButton : PanelContainer
    {
        private readonly EditorBlockIconTile _icon;
        private readonly Label _titleLabel;
        private readonly Label _tagLabel;
        private readonly Action _onHover;
        private readonly Action _onClick;
        private readonly bool _active;
        private bool _hovered;
        private float _scale;

        public PaletteTileButton(
            string title,
            string tag,
            BlocksHotbarSlot slot,
            BlockShape shape,
            bool active,
            float scale,
            Action onHover,
            Action onClick)
        {
            _active = active;
            _scale = scale;
            _onHover = onHover;
            _onClick = onClick;
            MouseFilter = MouseFilterEnum.Stop;
            MouseDefaultCursorShape = CursorShape.PointingHand;
            SizeFlagsHorizontal = SizeFlags.ExpandFill;

            var col = new VBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            col.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 3);
            AddChild(col);

            var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
            col.AddChild(center);

            _icon = new EditorBlockIconTile { TileSize = 36f };
            _icon.SetSlot(slot, shape, 0);
            center.AddChild(_icon);

            _titleLabel = new Label
            {
                Text = title,
                HorizontalAlignment = HorizontalAlignment.Center,
                ClipText = true,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            col.AddChild(_titleLabel);

            _tagLabel = new Label
            {
                Text = tag,
                HorizontalAlignment = HorizontalAlignment.Center,
                ClipText = true,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            col.AddChild(_tagLabel);

            MouseEntered += () =>
            {
                _hovered = true;
                ApplyChrome();
                _onHover();
            };
            MouseExited += () =>
            {
                _hovered = false;
                ApplyChrome();
            };

            ApplyChrome();
        }

        public void ApplyHudScale(float scale)
        {
            _scale = EditorHudStyle.ClampScale(scale);
            ApplyChrome();
        }

        public override void _GuiInput(InputEvent @event)
        {
            if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
            {
                AcceptEvent();
                _onClick();
            }
        }

        private void ApplyChrome()
        {
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(104f, _scale), EditorHudStyle.Px(90f, _scale));
            _icon.TileSize = EditorHudStyle.Px(44f, _scale);

            EditorButtonVisualState st = _active
                ? (_hovered ? EditorButtonVisualState.ActiveHover : EditorButtonVisualState.Active)
                : (_hovered ? EditorButtonVisualState.Hover : EditorButtonVisualState.Normal);

            StyleBoxFlat box = EditorHudStyle.MakeButtonBox(st, _scale, padH: 6f, padV: 7f);
            if (!_active && !_hovered)
            {
                box.BgColor = new Color(147f / 255f, 166f / 255f, 192f / 255f, 0.06f);
                box.BorderColor = EditorHudPalette.BorderSoft;
            }
            if (_hovered && !_active)
            {
                box.BgColor = EditorHudPalette.InfoSoft;
                box.BorderColor = EditorHudPalette.Info;
            }
            box.SetCornerRadiusAll(EditorHudStyle.Px(4f, _scale));
            AddThemeStyleboxOverride(EditorHudStyle.PropPanel, box);

            _titleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(11.5f, _scale));
            _titleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, _active || _hovered ? EditorHudPalette.Bright : EditorHudPalette.Text);
            _tagLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, Math.Max(9, EditorHudStyle.Px(9.5f, _scale)));
            _tagLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
        }
    }
}
