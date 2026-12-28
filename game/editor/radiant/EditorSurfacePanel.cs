using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Hud;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Docked Radiant workspace Surface Inspector and embedded Texture Browser panel (backlog R6).
///
/// Hosts two tabs:
/// <list type="bullet">
///   <item><b>Surface</b>: Shift X/Y, Scale X/Y, Rotation, Texture Lock toggle, Fit 1×1, Axial Reset,
///         Align to Edge, Hide Unseen Faces, and a live Layer Stack preview/editor committing single
///         undoable ops via <see cref="ApplyOpSink"/>.</item>
///   <item><b>Textures</b>: searchable, directory-grouped (<c>trak5x</c>, <c>phillipk2x</c>, <c>exx</c>,
///         <c>common</c>, <c>Favorites</c>, <c>Recent</c>) material browser rendering real T6 thumbnails
///         lazily from <see cref="EditorThumbnailCache"/>.</item>
/// </list>
/// Event/sync driven with zero <c>_Process</c> nodes and zero raw string-keyed Godot calls.
/// </summary>
public sealed partial class EditorSurfacePanel : EditorHudPanel
{
    public const float BaseWidthPx = 252f;

    private const string TabSurface = "surface";
    private const string TabTextures = "textures";
    private const int MaxRenderedTextureTiles = 160;
    private const float BaseThumbPx = 68f;

    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    private readonly bool _initialized;
    private readonly EditorSegmentedControl _tabStrip;

    // ---- Surface Inspector tab ----
    private readonly VBoxContainer _surfaceTab;
    private readonly HBoxContainer _matSummaryRow;
    private readonly TextureRect _matPreviewRect;
    private readonly VBoxContainer _matSummaryTextCol;
    private readonly Label _faceCountLabel;
    private readonly Label _matPathLabel;
    private readonly CheckBox _texLockCheck;

    private readonly Label _shiftCaption;
    private readonly HBoxContainer _shiftRow;
    private readonly LineEdit _shiftXInput;
    private readonly LineEdit _shiftYInput;

    private readonly Label _scaleCaption;
    private readonly HBoxContainer _scaleRow;
    private readonly LineEdit _scaleXInput;
    private readonly LineEdit _scaleYInput;

    private readonly Label _rotCaption;
    private readonly HBoxContainer _rotRow;
    private readonly LineEdit _rotInput;
    private readonly EditorHudButton _rotMinus15Btn;
    private readonly EditorHudButton _rotPlus15Btn;
    private readonly EditorHudButton _rot90Btn;

    private readonly GridContainer _actionsGrid;
    private readonly EditorHudButton _fitBtn;
    private readonly EditorHudButton _axialBtn;
    private readonly EditorHudButton _alignEdgeBtn;
    private readonly EditorHudButton _hideUnseenBtn;

    private readonly HSeparator _layersSep;
    private readonly Label _layersHeader;
    private readonly VBoxContainer _layersList;
    private readonly HBoxContainer _addLayerRow;
    private readonly LineEdit _addLayerMatInput;
    private readonly OptionButton _addLayerBlendChoice;
    private readonly EditorHudButton _addLayerBtn;

    // ---- Texture Browser tab ----
    private readonly VBoxContainer _texturesTab;
    private readonly LineEdit _texSearchInput;
    private readonly HBoxContainer _texFilterRow;
    private readonly OptionButton _texGroupDropdown;
    private readonly CheckBox _showToolShadersCheck;
    private readonly Label _texCountLabel;
    private readonly ScrollContainer _texScroll;
    private readonly GridContainer _texGrid;
    private readonly Label _texEmptyLabel;

    private readonly EditorMaterialBrowserModel _browserModel = new();
    private readonly List<TextureTileBinding> _tiles = new();
    private readonly List<string> _groupIds = new();

    private string _activeTab = TabSurface;
    private bool _textureGridDirty;
    private VmapDocument? _doc;
    private EditorSurfaceSnapshot _snapshot = EditorSurfaceSnapshot.Empty;
    private int _lastGeomVersion = -1;
    private int _lastSelHash;
    private bool _lastTexLock = true;
    private bool _hasSurfaceCache;
    private bool _suppressSignals;

    public EditorSurfacePanel() : this(null, null)
    {
    }

    public EditorSurfacePanel(Func<IVmapOp, bool>? applyOpSink, Action<string>? commandSink = null)
    {
        ApplyOpSink = applyOpSink;
        CommandSink = commandSink;

        PanelId = "radiant.surface";
        Name = "EditorSurfacePanel";

        _tabStrip = new EditorSegmentedControl
        {
            Name = "SurfaceTabStrip",
            ItemRole = EditorButtonRole.UnderlineTab,
        };
        _tabStrip.SetItems(new[]
        {
            new EditorSegmentItem(TabSurface, "Surface", EditorIconId.ToolFace, Tooltip: "Inspect and align selected face UVs and material layers"),
            new EditorSegmentItem(TabTextures, "Textures", EditorIconId.ToolShader, Tooltip: "Browse grouped texture thumbnails and click to apply"),
        });
        _tabStrip.Select(TabSurface, notify: false);
        _tabStrip.SelectionChanged += SelectTab;
        Body.AddChild(_tabStrip);

        // =========================================================================
        //  Tab 1: Surface Inspector
        // =========================================================================
        _surfaceTab = new VBoxContainer
        {
            Name = "SurfaceTab",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_surfaceTab);

        _matSummaryRow = new HBoxContainer
        {
            Name = "MaterialSummaryRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _surfaceTab.AddChild(_matSummaryRow);

        _matPreviewRect = new TextureRect
        {
            Name = "MaterialPreview",
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _matSummaryRow.AddChild(_matPreviewRect);

        _matSummaryTextCol = new VBoxContainer
        {
            Name = "MaterialTextCol",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _matSummaryRow.AddChild(_matSummaryTextCol);

        _faceCountLabel = new Label
        {
            Name = "FaceCountLabel",
            Text = "No face selected",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _matSummaryTextCol.AddChild(_faceCountLabel);

        _matPathLabel = new Label
        {
            Name = "MaterialPathLabel",
            Text = "(none)",
            ClipText = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _matSummaryTextCol.AddChild(_matPathLabel);

        _texLockCheck = new CheckBox
        {
            Name = "TextureLockCheck",
            Text = "Texture lock (move UVs with geometry)",
            ButtonPressed = true,
            FocusMode = FocusModeEnum.None,
        };
        _texLockCheck.Toggled += on =>
        {
            if (!_suppressSignals)
                CommandSink?.Invoke($"cl_editor_texture_lock {(on ? "1" : "0")}");
        };
        _texLockCheck.MouseEntered += () => EmitHover("Texture Lock", "Keeps face textures anchored to brush geometry when moving, rotating, or scaling.");
        _texLockCheck.MouseExited += ClearHover;
        _surfaceTab.AddChild(_texLockCheck);

        // Shift X / Y
        _shiftCaption = MakeCaption("Shift (U / V offset)");
        _surfaceTab.AddChild(_shiftCaption);
        _shiftRow = new HBoxContainer { Name = "ShiftRow", MouseFilter = MouseFilterEnum.Ignore };
        _surfaceTab.AddChild(_shiftRow);
        _shiftXInput = MakeNumericInput("ShiftX", "U");
        _shiftYInput = MakeNumericInput("ShiftY", "V");
        _shiftXInput.TextSubmitted += _ => CommitShift();
        _shiftYInput.TextSubmitted += _ => CommitShift();
        _shiftRow.AddChild(_shiftXInput);
        _shiftRow.AddChild(_shiftYInput);

        // Scale X / Y
        _scaleCaption = MakeCaption("Scale (units per tile U / V)");
        _surfaceTab.AddChild(_scaleCaption);
        _scaleRow = new HBoxContainer { Name = "ScaleRow", MouseFilter = MouseFilterEnum.Ignore };
        _surfaceTab.AddChild(_scaleRow);
        _scaleXInput = MakeNumericInput("ScaleX", "64");
        _scaleYInput = MakeNumericInput("ScaleY", "64");
        _scaleXInput.TextSubmitted += _ => CommitScale();
        _scaleYInput.TextSubmitted += _ => CommitScale();
        _scaleRow.AddChild(_scaleXInput);
        _scaleRow.AddChild(_scaleYInput);

        // Rotation
        _rotCaption = MakeCaption("Rotation (degrees)");
        _surfaceTab.AddChild(_rotCaption);
        _rotRow = new HBoxContainer { Name = "RotationRow", MouseFilter = MouseFilterEnum.Ignore };
        _surfaceTab.AddChild(_rotRow);
        _rotInput = MakeNumericInput("RotDeg", "0°");
        _rotInput.TextSubmitted += _ => CommitAbsoluteRotation();
        _rotRow.AddChild(_rotInput);

        _rotMinus15Btn = MakeHoverButton("-15°", null, "Rotate -15°", "Rotates the texture 15 degrees counter-clockwise.", () => CommitRelativeRotation(-15f));
        _rotPlus15Btn = MakeHoverButton("+15°", null, "Rotate +15°", "Rotates the texture 15 degrees clockwise.", () => CommitRelativeRotation(15f));
        _rot90Btn = MakeHoverButton("90°", null, "Rotate 90°", "Rotates the texture 90 degrees clockwise.", () => CommitRelativeRotation(90f));
        _rotRow.AddChild(_rotMinus15Btn);
        _rotRow.AddChild(_rotPlus15Btn);
        _rotRow.AddChild(_rot90Btn);

        // Alignment & utility actions (2x2 grid)
        _actionsGrid = new GridContainer { Name = "SurfaceActionsGrid", Columns = 2, MouseFilter = MouseFilterEnum.Ignore };
        _surfaceTab.AddChild(_actionsGrid);

        _fitBtn = MakeHoverButton("Fit 1×1", EditorIconId.ActionSnap, "Fit Texture", "Scales and aligns the texture so one exact tile spans each selected face.", CommitFit);
        _axialBtn = MakeHoverButton("Axial", EditorIconId.ActionGrid, "Axial Reset", "Resets UVs to world-grid axial alignment with zero shift or rotation.", CommitAxial);
        _alignEdgeBtn = MakeHoverButton("Align Edge", EditorIconId.ToolEdge, "Align to Edge", "Rotates and anchors texture axes cleanly along the face's polygon edge.", CommitAlignEdge);
        _hideUnseenBtn = MakeHoverButton("Hide Unseen", EditorIconId.ActionHide, "Hide Unseen Faces", "Marks completely buried solid brush faces as common/caulk to save draw cost.", CommitHideUnseen);

        _actionsGrid.AddChild(_fitBtn);
        _actionsGrid.AddChild(_axialBtn);
        _actionsGrid.AddChild(_alignEdgeBtn);
        _actionsGrid.AddChild(_hideUnseenBtn);

        // Layer stack preview & editor
        _layersSep = new HSeparator { Name = "LayersSep", MouseFilter = MouseFilterEnum.Ignore };
        _surfaceTab.AddChild(_layersSep);

        _layersHeader = MakeCaption("Layer stack (0)");
        _surfaceTab.AddChild(_layersHeader);

        _layersList = new VBoxContainer { Name = "LayersList", MouseFilter = MouseFilterEnum.Ignore };
        _surfaceTab.AddChild(_layersList);

        _addLayerRow = new HBoxContainer { Name = "AddLayerRow", MouseFilter = MouseFilterEnum.Ignore };
        _surfaceTab.AddChild(_addLayerRow);

        _addLayerMatInput = new LineEdit
        {
            Name = "AddLayerMaterialInput",
            PlaceholderText = "overlay material…",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _addLayerMatInput.TextSubmitted += _ => CommitAddLayer();
        _addLayerRow.AddChild(_addLayerMatInput);

        _addLayerBlendChoice = new OptionButton
        {
            Name = "AddLayerBlendChoice",
            FocusMode = FocusModeEnum.None,
        };
        _addLayerBlendChoice.AddItem("Alpha", (int)VmapBlend.Alpha);
        _addLayerBlendChoice.AddItem("Vertex", (int)VmapBlend.Vertex);
        _addLayerBlendChoice.AddItem("Add", (int)VmapBlend.Add);
        _addLayerBlendChoice.AddItem("Mul", (int)VmapBlend.Multiply);
        _addLayerRow.AddChild(_addLayerBlendChoice);

        _addLayerBtn = MakeHoverButton("+", null, "Add Layer", "Appends an overlay material layer onto the selected face(s).", CommitAddLayer);
        _addLayerRow.AddChild(_addLayerBtn);

        // =========================================================================
        //  Tab 2: Embedded Texture Browser (T6 Thumbnails)
        // =========================================================================
        _texturesTab = new VBoxContainer
        {
            Name = "TexturesTab",
            Visible = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_texturesTab);

        _texSearchInput = new LineEdit
        {
            Name = "TextureSearchInput",
            PlaceholderText = "Search textures (trak5x, floor, trim…)",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _texSearchInput.TextChanged += _ => RebuildTextureGrid();
        _texturesTab.AddChild(_texSearchInput);

        _texFilterRow = new HBoxContainer { Name = "TextureFilterRow", MouseFilter = MouseFilterEnum.Ignore };
        _texturesTab.AddChild(_texFilterRow);

        _texGroupDropdown = new OptionButton
        {
            Name = "TextureGroupDropdown",
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _texGroupDropdown.ItemSelected += _ => RebuildTextureGrid();
        _texFilterRow.AddChild(_texGroupDropdown);

        _texCountLabel = new Label
        {
            Name = "TextureCountLabel",
            Text = "0",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _texFilterRow.AddChild(_texCountLabel);

        _showToolShadersCheck = new CheckBox
        {
            Name = "ShowToolShadersCheck",
            Text = "Include common/tool shaders",
            ButtonPressed = false,
            FocusMode = FocusModeEnum.None,
        };
        _showToolShadersCheck.Toggled += _ =>
        {
            RebuildGroupDropdown();
            RebuildTextureGrid();
        };
        _texturesTab.AddChild(_showToolShadersCheck);

        _texScroll = new ScrollContainer
        {
            Name = "TextureGridScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _texturesTab.AddChild(_texScroll);

        _texGrid = new GridContainer
        {
            Name = "TextureGrid",
            Columns = 3,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _texScroll.AddChild(_texGrid);

        _texEmptyLabel = new Label
        {
            Name = "TextureEmptyLabel",
            Text = "No textures loaded",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _texturesTab.AddChild(_texEmptyLabel);

        RebuildGroupDropdown();

        _initialized = true;
        ApplyPanelChrome();
    }

    /// <summary>Underlying searchable/grouped material browser model (favorites, recents, groups).</summary>
    public EditorMaterialBrowserModel BrowserModel => _browserModel;

    /// <summary>Shared T6 lazy thumbnail cache wired from <c>NetGame.EditorThumbnails()</c>.</summary>
    public EditorThumbnailCache? Thumbnails { get; set; }

    /// <summary>Undoable op sink wired to <c>EditorController.CommitOp</c> + world refresh.</summary>
    public Func<IVmapOp, bool>? ApplyOpSink { get; set; }

    /// <summary>Console command sink fallback for texture lock toggle or shader apply.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Hover explanation signal mirrored into the Radiant status bar.</summary>
    public event Action<string>? HoverExplanationChanged;

    /// <summary>Raised when a surface action cannot run (e.g. clicking Fit with no face selected).</summary>
    public event Action<string>? RefusalRaised;

    /// <summary>True when any text input inside this panel holds keyboard focus.</summary>
    public bool HasTextInputFocus
        => _shiftXInput.HasFocus()
           || _shiftYInput.HasFocus()
           || _scaleXInput.HasFocus()
           || _scaleYInput.HasFocus()
           || _rotInput.HasFocus()
           || _addLayerMatInput.HasFocus()
           || _texSearchInput.HasFocus();

    /// <summary>Focus the Surface Inspector tab (<c>S</c> shortcut).</summary>
    public void ShowSurfaceInspector()
    {
        SetCollapsed(false);
        SelectTab(TabSurface);
    }

    /// <summary>Focus the embedded Texture Browser tab (<c>T</c> shortcut).</summary>
    public void ShowTextureBrowser()
    {
        SetCollapsed(false);
        SelectTab(TabTextures);
    }

    /// <summary>True when the embedded Texture Browser tab is currently selected.</summary>
    public bool IsTexturesTabActive => _activeTab == TabTextures;

    /// <summary>Populate the embedded Texture Browser with the asset system's shader catalog.</summary>
    public void SetMaterials(IEnumerable<string> materialNames)
    {
        _browserModel.SetMaterials(materialNames);
        RebuildGroupDropdown();
        if (_activeTab == TabTextures && Visible)
        {
            _textureGridDirty = false;
            RebuildTextureGrid();
        }
        else
        {
            _textureGridDirty = true;
        }
    }

    /// <summary>
    /// Incrementally synchronize surface fields from the live document and selection, and pump lazy T6
    /// thumbnail uploads for visible tiles when the Textures tab or primary swatch needs them.
    /// </summary>
    public void Sync(
        VmapDocument? doc,
        IReadOnlyList<VmapSelection>? selection,
        int geometryVersion = 0,
        bool textureLock = true)
    {
        int selHash = ComputeFaceSelectionHash(selection);
        bool surfaceChanged = !_hasSurfaceCache
            || !ReferenceEquals(doc, _doc)
            || geometryVersion != _lastGeomVersion
            || selHash != _lastSelHash
            || textureLock != _lastTexLock;

        if (surfaceChanged)
        {
            _hasSurfaceCache = true;
            _doc = doc;
            _lastGeomVersion = geometryVersion;
            _lastSelHash = selHash;
            _lastTexLock = textureLock;
            _snapshot = EditorSurfaceModel.BuildSnapshot(doc, selection, textureLock);
            ApplySurfaceSnapshot();
        }

        RefreshVisibleThumbnails();
    }

    /// <summary>Poll <see cref="Thumbnails"/> for the primary swatch and any rendered texture tiles.</summary>
    public void RefreshVisibleThumbnails()
    {
        if (Thumbnails is not { } thumbs)
            return;

        thumbs.BeginFrame();

        if (_snapshot.HasTargets && !_snapshot.IsMaterialMixed && _snapshot.Material.Length > 0)
        {
            Texture2D? preview = thumbs.Peek(_snapshot.Material);
            if (preview is not null)
                _matPreviewRect.Texture = preview;
            else if (!thumbs.IsMiss(_snapshot.Material))
                thumbs.Request(_snapshot.Material);
        }

        if (!_texturesTab.Visible)
            return;

        for (int i = 0; i < _tiles.Count; i++)
        {
            TextureTileBinding tile = _tiles[i];
            if (tile.Resolved)
                continue;

            Texture2D? tex = thumbs.Peek(tile.MaterialPath);
            if (tex is not null)
            {
                tile.ImageRect.Texture = tex;
                tile.FallbackLabel.Visible = false;
                tile.Resolved = true;
            }
            else if (thumbs.IsMiss(tile.MaterialPath))
            {
                tile.FallbackLabel.Text = "?";
                tile.FallbackLabel.Visible = true;
                tile.Resolved = true;
            }
            else
            {
                thumbs.Request(tile.MaterialPath);
            }
        }
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (!_initialized)
            return;

        float s = HudScale;
        CustomMinimumSize = new Vector2(EditorHudStyle.Px(BaseWidthPx, s), 0f);
        _tabStrip.HudScale = s;

        int sep = EditorHudStyle.Px(6, s);
        _surfaceTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _texturesTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _matSummaryRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _shiftRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _scaleRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _rotRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _actionsGrid.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(4, s));
        _actionsGrid.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, s));
        _layersList.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, s));
        _addLayerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _texFilterRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        _texGrid.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(4, s));
        _texGrid.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, s));

        int previewSide = EditorHudStyle.Px(40, s);
        _matPreviewRect.CustomMinimumSize = new Vector2(previewSide, previewSide);

        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        _faceCountLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _faceCountLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        _matPathLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _matPathLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Info);
        _texCountLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _texCountLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _texEmptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _texEmptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

        var sideBox = new StyleBoxFlat
        {
            BgColor = EditorHudPalette.SurfaceSolid,
            BorderColor = EditorHudPalette.Border,
            BorderWidthLeft = 1,
            BorderWidthRight = 0,
            BorderWidthTop = 0,
            BorderWidthBottom = 0,
            AntiAliasing = false,
        };
        AddThemeStyleboxOverride(EditorHudStyle.PropPanel, sideBox);
        SetBodyPadding(EditorHudStyle.Px(10, s), EditorHudStyle.Px(8, s));

        _rotMinus15Btn.HudScale = s;
        _rotPlus15Btn.HudScale = s;
        _rot90Btn.HudScale = s;
        _fitBtn.HudScale = s;
        _axialBtn.HudScale = s;
        _alignEdgeBtn.HudScale = s;
        _hideUnseenBtn.HudScale = s;
        _addLayerBtn.HudScale = s;

        _texScroll.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(220, s));
    }

    private void SelectTab(string tabId)
    {
        _activeTab = string.Equals(tabId, TabTextures, StringComparison.Ordinal) ? TabTextures : TabSurface;
        _tabStrip.Select(_activeTab, notify: false);
        _surfaceTab.Visible = _activeTab == TabSurface;
        _texturesTab.Visible = _activeTab == TabTextures;
        if (_activeTab == TabTextures)
        {
            if (_textureGridDirty)
            {
                _textureGridDirty = false;
                RebuildTextureGrid();
            }
            RefreshVisibleThumbnails();
        }
    }

    private void ApplySurfaceSnapshot()
    {
        _suppressSignals = true;
        _texLockCheck.ButtonPressed = _snapshot.TextureLock;
        _suppressSignals = false;

        bool has = _snapshot.HasTargets;
        _faceCountLabel.Text = has
            ? $"{_snapshot.FaceCount} face{(_snapshot.FaceCount == 1 ? "" : "s")} selected"
            : "No face selected";
        _matPathLabel.Text = has
            ? EditorInspectorModel.FormatDisplayMaterial(_snapshot.Material)
            : "(none)";
        _matPathLabel.TooltipText = _snapshot.Material;
        if (!has || _snapshot.IsMaterialMixed)
            _matPreviewRect.Texture = null;

        SetField(_shiftXInput, has, _snapshot.IsShiftXMixed, _snapshot.ShiftX);
        SetField(_shiftYInput, has, _snapshot.IsShiftYMixed, _snapshot.ShiftY);
        SetField(_scaleXInput, has, _snapshot.IsScaleXMixed, _snapshot.ScaleX);
        SetField(_scaleYInput, has, _snapshot.IsScaleYMixed, _snapshot.ScaleY);
        SetField(_rotInput, has, _snapshot.IsRotationMixed, _snapshot.RotationDegrees);

        _rotMinus15Btn.Disabled = !has;
        _rotPlus15Btn.Disabled = !has;
        _rot90Btn.Disabled = !has;
        _fitBtn.Disabled = !has;
        _axialBtn.Disabled = !has;
        _alignEdgeBtn.Disabled = !has;
        _addLayerMatInput.Editable = has;
        _addLayerBtn.Disabled = !has;

        RebuildLayerList();
    }

    private void RebuildLayerList()
    {
        while (_layersList.GetChildCount() > 0)
        {
            Node child = _layersList.GetChild(0);
            _layersList.RemoveChild(child);
            child.QueueFree();
        }

        _layersHeader.Text = _snapshot.IsLayerCountMixed
            ? $"Layer stack ({_snapshot.LayerCount}, mixed)"
            : $"Layer stack ({_snapshot.LayerCount})";

        if (!_snapshot.HasTargets || _snapshot.Layers.Count == 0)
            return;

        float s = HudScale;
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        for (int i = 0; i < _snapshot.Layers.Count; i++)
        {
            EditorSurfaceLayerSummary layer = _snapshot.Layers[i];
            var row = new HBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));

            string tag = layer.Index == 0 ? "Base" : layer.Blend.ToString();
            var lbl = new Label
            {
                Text = $"#{layer.Index} {tag} · {EditorInspectorModel.FormatDisplayMaterial(layer.Material)}",
                ClipText = true,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                TooltipText = layer.Material,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, layer.Index == 0 ? EditorHudPalette.Bright : EditorHudPalette.Text);
            row.AddChild(lbl);

            if (layer.Index > 0)
            {
                int removeIdx = layer.Index;
                var rmBtn = new EditorHudButton(label: null, icon: EditorIconId.Close, compact: true, scale: s)
                {
                    TooltipText = $"Remove overlay layer #{removeIdx}",
                };
                rmBtn.Pressed += () => CommitRemoveLayer(removeIdx);
                row.AddChild(rmBtn);
            }

            _layersList.AddChild(row);
        }

        SyncInteractivity();
    }

    private void RebuildGroupDropdown()
    {
        string prevGroup = _texGroupDropdown.Selected >= 0 && _texGroupDropdown.Selected < _groupIds.Count
            ? _groupIds[_texGroupDropdown.Selected]
            : EditorMaterialBrowserModel.AllGroupId;

        _texGroupDropdown.Clear();
        _groupIds.Clear();

        List<EditorMaterialGroupInfo> groups = _browserModel.BuildGroups(_showToolShadersCheck.ButtonPressed);
        int selectedIdx = 0;
        for (int i = 0; i < groups.Count; i++)
        {
            EditorMaterialGroupInfo g = groups[i];
            _groupIds.Add(g.GroupId);
            _texGroupDropdown.AddItem($"{g.Label} ({g.Count})", i);
            if (string.Equals(g.GroupId, prevGroup, StringComparison.OrdinalIgnoreCase))
                selectedIdx = i;
        }

        if (_groupIds.Count > 0)
            _texGroupDropdown.Select(selectedIdx);
    }

    private void RebuildTextureGrid()
    {
        _tiles.Clear();
        while (_texGrid.GetChildCount() > 0)
        {
            Node child = _texGrid.GetChild(0);
            _texGrid.RemoveChild(child);
            child.QueueFree();
        }

        string groupId = _texGroupDropdown.Selected >= 0 && _texGroupDropdown.Selected < _groupIds.Count
            ? _groupIds[_texGroupDropdown.Selected]
            : EditorMaterialBrowserModel.AllGroupId;

        List<EditorMaterialEntry> items = _browserModel.Filter(
            _texSearchInput.Text,
            groupId,
            _showToolShadersCheck.ButtonPressed);

        _texCountLabel.Text = items.Count.ToString(CultureInfo.InvariantCulture);
        _texEmptyLabel.Visible = items.Count == 0;
        if (items.Count == 0)
            return;

        float s = HudScale;
        int thumbPx = EditorHudStyle.Px(BaseThumbPx, s);
        int captionPx = EditorHudStyle.Px(11, s);
        int shown = Math.Min(items.Count, MaxRenderedTextureTiles);

        for (int i = 0; i < shown; i++)
        {
            EditorMaterialEntry item = items[i];
            var tilePanel = new PanelContainer
            {
                MouseFilter = MouseFilterEnum.Stop,
                MouseDefaultCursorShape = CursorShape.PointingHand,
                TooltipText = $"{item.MaterialPath}\nClick to apply · Right-click to toggle favorite",
            };
            tilePanel.AddThemeStyleboxOverride(
                EditorHudStyle.PropPanel,
                EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Normal, s, padH: 3f, padV: 3f));

            var col = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            col.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));
            tilePanel.AddChild(col);

            var imgFrame = new PanelContainer
            {
                CustomMinimumSize = new Vector2(thumbPx, thumbPx),
                MouseFilter = MouseFilterEnum.Ignore,
            };
            imgFrame.AddThemeStyleboxOverride(
                EditorHudStyle.PropPanel,
                new StyleBoxFlat { BgColor = EditorHudPalette.KeyLip });
            col.AddChild(imgFrame);

            var imgRect = new TextureRect
            {
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            imgRect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            imgFrame.AddChild(imgRect);

            var fallbackLbl = new Label
            {
                Text = "…",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            fallbackLbl.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            fallbackLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            fallbackLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
            imgFrame.AddChild(fallbackLbl);

            var nameLbl = new Label
            {
                Text = item.IsFavorite ? $"★ {item.LeafName}" : item.LeafName,
                ClipText = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            nameLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
            nameLbl.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                item.IsFavorite ? EditorHudPalette.Warn : EditorHudPalette.Text);
            col.AddChild(nameLbl);

            string matPath = item.MaterialPath;
            tilePanel.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton { Pressed: true } mb)
                {
                    if (mb.ButtonIndex == MouseButton.Left)
                    {
                        ApplyMaterialFromBrowser(matPath);
                        tilePanel.AcceptEvent();
                    }
                    else if (mb.ButtonIndex == MouseButton.Right)
                    {
                        _browserModel.ToggleFavorite(matPath);
                        RebuildGroupDropdown();
                        RebuildTextureGrid();
                        tilePanel.AcceptEvent();
                    }
                }
            };
            tilePanel.MouseEntered += () => EmitHover(
                item.LeafName,
                $"Click to apply {matPath} to selected face(s); right-click to toggle favorite.");
            tilePanel.MouseExited += ClearHover;

            _texGrid.AddChild(tilePanel);
            _tiles.Add(new TextureTileBinding(matPath, imgRect, fallbackLbl));
        }

        RefreshVisibleThumbnails();
        SyncInteractivity();
    }

    private void ApplyMaterialFromBrowser(string materialPath)
    {
        _browserModel.RecordRecent(materialPath);

        if (_doc is not null && _snapshot.HasTargets)
        {
            IVmapOp? op = EditorSurfaceModel.BuildSetMaterialOp(_doc, _snapshot.Targets, materialPath);
            if (op is not null && ApplyOpSink?.Invoke(op) == true)
            {
                _hasSurfaceCache = false;
                _snapshot = EditorSurfaceModel.BuildSnapshot(_doc, _snapshot.Targets, _snapshot.TextureLock);
                ApplySurfaceSnapshot();
                RebuildGroupDropdown();
                return;
            }
        }

        CommandSink?.Invoke($"editor_shader set {materialPath}");
        RebuildGroupDropdown();
    }

    // ---- Surface edit commits ----

    private void CommitShift()
    {
        if (!RequireTargets("shift") || _doc is null)
            return;
        float sx = TryParseOrFallback(_shiftXInput.Text, _snapshot.ShiftX);
        float sy = TryParseOrFallback(_shiftYInput.Text, _snapshot.ShiftY);
        CommitSurfaceOp(EditorSurfaceModel.BuildShiftOp(_doc, _snapshot.Targets, sx, sy, relative: false));
    }

    private void CommitScale()
    {
        if (!RequireTargets("scale") || _doc is null)
            return;
        float sx = TryParseOrFallback(_scaleXInput.Text, _snapshot.ScaleX);
        float sy = TryParseOrFallback(_scaleYInput.Text, _snapshot.ScaleY);
        CommitSurfaceOp(EditorSurfaceModel.BuildScaleOp(_doc, _snapshot.Targets, sx, sy, relative: false));
    }

    private void CommitAbsoluteRotation()
    {
        if (!RequireTargets("rotate") || _doc is null)
            return;
        if (EditorInspectorModel.TryParseAngle(_rotInput.Text, out float deg))
            CommitSurfaceOp(EditorSurfaceModel.BuildRotateOp(_doc, _snapshot.Targets, deg, relative: false));
    }

    private void CommitRelativeRotation(float deltaDegrees)
    {
        if (!RequireTargets("rotate") || _doc is null)
            return;
        CommitSurfaceOp(EditorSurfaceModel.BuildRotateOp(_doc, _snapshot.Targets, deltaDegrees, relative: true));
    }

    private void CommitFit()
    {
        if (!RequireTargets("fit") || _doc is null)
            return;
        CommitSurfaceOp(EditorSurfaceModel.BuildFitOp(_doc, _snapshot.Targets, 1f, 1f));
    }

    private void CommitAxial()
    {
        if (!RequireTargets("axial") || _doc is null)
            return;
        CommitSurfaceOp(EditorSurfaceModel.BuildAxialResetOp(_doc, _snapshot.Targets));
    }

    private void CommitAlignEdge()
    {
        if (!RequireTargets("align_edge") || _doc is null)
            return;
        CommitSurfaceOp(EditorSurfaceModel.BuildAlignEdgeOp(_doc, _snapshot.Targets, 0));
    }

    private void CommitHideUnseen()
    {
        if (_doc is null)
            return;
        (IVmapOp? op, int hidden) = EditorSurfaceModel.BuildHideUnseenOp(_doc);
        if (op is null || hidden == 0)
        {
            RefusalRaised?.Invoke("No buried solid brush faces found to mark as common/caulk.");
            return;
        }
        CommitSurfaceOp(op);
    }

    private void CommitAddLayer()
    {
        if (!RequireTargets("add_layer") || _doc is null)
            return;
        string mat = _addLayerMatInput.Text?.Trim() ?? string.Empty;
        if (mat.Length == 0)
            return;
        VmapBlend blend = (VmapBlend)_addLayerBlendChoice.GetSelectedId();
        if (CommitSurfaceOp(EditorSurfaceModel.BuildAddLayerOp(_doc, _snapshot.Targets, mat, blend, blend == VmapBlend.Vertex ? 0 : -1)))
            _addLayerMatInput.Text = string.Empty;
    }

    private void CommitRemoveLayer(int layerIndex)
    {
        if (!RequireTargets("remove_layer") || _doc is null)
            return;
        CommitSurfaceOp(EditorSurfaceModel.BuildRemoveLayerOp(_doc, _snapshot.Targets, layerIndex));
    }

    private bool RequireTargets(string actionId)
    {
        if (_snapshot.HasTargets)
            return true;
        string msg = EditorRadiantStatusModel.ExplainRefusal(actionId, 0, 0, 0, 0)
            ?? "Select a brush or face first to edit surface alignment.";
        RefusalRaised?.Invoke(msg);
        return false;
    }

    private bool CommitSurfaceOp(IVmapOp? op)
    {
        if (op is null || _doc is null)
            return false;
        if (ApplyOpSink?.Invoke(op) != true)
            return false;

        _hasSurfaceCache = false;
        _snapshot = EditorSurfaceModel.BuildSnapshot(_doc, _snapshot.Targets, _snapshot.TextureLock);
        ApplySurfaceSnapshot();
        return true;
    }

    private void SetField(LineEdit edit, bool enabled, bool mixed, float value)
    {
        edit.Editable = enabled;
        if (edit.HasFocus())
            return;
        if (!enabled)
        {
            edit.Text = string.Empty;
            edit.PlaceholderText = "--";
            return;
        }
        edit.Text = mixed ? string.Empty : EditorInspectorModel.FormatCoord(value);
        edit.PlaceholderText = mixed ? EditorInspectorModel.MixedLabel : "0";
    }

    private EditorHudButton MakeHoverButton(
        string label,
        EditorIconId? icon,
        string hoverTitle,
        string hoverExplanation,
        Action onPressed)
    {
        var btn = new EditorHudButton(label, icon, compact: true, scale: HudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = hoverExplanation,
        };
        btn.Pressed += onPressed;
        btn.MouseEntered += () => EmitHover(hoverTitle, hoverExplanation);
        btn.MouseExited += ClearHover;
        return btn;
    }

    private void EmitHover(string label, string explanation)
        => HoverExplanationChanged?.Invoke(EditorRadiantStatusModel.FormatHoverExplanation(label, explanation));

    private void ClearHover()
        => HoverExplanationChanged?.Invoke(string.Empty);

    private static Label MakeCaption(string text)
    {
        var lbl = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        return lbl;
    }

    private static LineEdit MakeNumericInput(string name, string placeholder) => new()
    {
        Name = name,
        PlaceholderText = placeholder,
        SizeFlagsHorizontal = SizeFlags.ExpandFill,
    };

    private static float TryParseOrFallback(string? text, float fallback)
        => EditorInspectorModel.TryParseCoord(text, out float parsed) ? parsed : fallback;

    private static int ComputeFaceSelectionHash(IReadOnlyList<VmapSelection>? selection)
    {
        if (selection is null || selection.Count == 0)
            return 0;
        var hc = new HashCode();
        hc.Add(selection.Count);
        for (int i = 0; i < selection.Count; i++)
        {
            hc.Add(selection[i].Kind);
            hc.Add(selection[i].BrushId);
            hc.Add(selection[i].FaceIndex);
        }
        return hc.ToHashCode();
    }

    private sealed class TextureTileBinding
    {
        public TextureTileBinding(string materialPath, TextureRect imageRect, Label fallbackLabel)
        {
            MaterialPath = materialPath;
            ImageRect = imageRect;
            FallbackLabel = fallbackLabel;
        }

        public string MaterialPath { get; }
        public TextureRect ImageRect { get; }
        public Label FallbackLabel { get; }
        public bool Resolved { get; set; }
    }
}
