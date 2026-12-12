using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Decor;

/// <summary>
/// In-editor "Make your own style" panel for cloning, live-editing, validating, and saving
/// procedural decoration <c>.vtheme</c> packs (backlog D21, overhaul plan §11.5–§11.6 &amp; §15 O3-A).
///
/// Built on <see cref="EditorHudPanel"/> and <see cref="EditorHudStyle"/> with a 4-tab workflow:
/// <list type="number">
///   <item><b>Style &amp; Variant</b> — metadata, keep switches, variant management, live 5-knob colour
///     grading with graded swatch preview, weathering/greenery biases, lighting, sky, and fog.</item>
///   <item><b>Surfaces &amp; Blending</b> — all 17 <see cref="SurfaceRole"/> stacks with base texture,
///     UV scale, base colour grade, and 0–3 weathering/plant-growth overlay layers.</item>
///   <item><b>Kit Pieces</b> — scrollable <see cref="DecorKitRule"/> list with enable/disable toggle,
///     add/duplicate/remove, kit picker from <see cref="DecorKitGeometry"/>, fairness-clamped relief,
///     spacing, density, dial sensitivity, optional light emission, and D16 plain-language reason.</item>
///   <item><b>Preview &amp; Save</b> — live <see cref="DecorThemeValidator"/> status &amp; diagnostics,
///     draft undo/redo, live viewport preview trigger, canonical <c>.vtheme</c> preview, and atomic
///     save to <c>decor/themes/&lt;id&gt;.vtheme</c>.</item>
/// </list>
/// Strictly event-driven: zero <c>_Process</c> nodes and zero <c>XG0001</c> string-keyed Godot calls.
/// </summary>
public sealed partial class EditorStyleEditorPanel : EditorHudPanel
{
    private const float BaseWidthPx = 640f;
    private const float BaseScrollHeightPx = 470f;
    private const float TopOffsetPx = 100f;

    private const string TabStyle = "style";
    private const string TabSurfaces = "surfaces";
    private const string TabKit = "kit";
    private const string TabPreview = "preview";

    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    // Reference sample colours for the live colour-grade swatch strip (neutral grey, warm stone, steel, moss).
    private static readonly NVec3[] GradePreviewSamples =
    {
        new(0.68f, 0.68f, 0.68f),
        new(0.76f, 0.64f, 0.50f),
        new(0.52f, 0.60f, 0.70f),
        new(0.42f, 0.62f, 0.36f),
    };

    private readonly bool _initialized;

    // ---- Top navigation + status bar ----
    private readonly HBoxContainer _topBarRow;
    private readonly EditorSegmentedControl _tabStrip;
    private readonly EditorHudChip _statusChip;

    // ---- Scrollable tab host ----
    private readonly ScrollContainer _tabScroll;
    private readonly VBoxContainer _tabContentHost;

    // ---- Tab 1: Style & Variant ----
    private readonly VBoxContainer _styleTab;
    private readonly LineEdit _displayNameEdit;
    private readonly LineEdit _themeIdEdit;
    private readonly EditorHudButton _sanitizeIdBtn;
    private readonly OptionButton _categoryOption;
    private readonly LineEdit _tagsEdit;
    private readonly LineEdit _descriptionEdit;
    private readonly CheckBox _keepCollisionCheck;
    private readonly CheckBox _keepItemsCheck;
    private readonly CheckBox _keepCustomTexCheck;
    private readonly CheckBox _keepCustomLightsCheck;

    private readonly OptionButton _variantOption;
    private readonly EditorHudButton _addVariantBtn;
    private readonly EditorHudButton _dupVariantBtn;
    private readonly EditorHudButton _removeVariantBtn;
    private readonly LineEdit _variantNameEdit;
    private readonly LineEdit _variantIdEdit;
    private readonly ColorGradeEditor _variantGradeEditor;

    private readonly SliderField _dirtBiasSlider;
    private readonly SliderField _wearBiasSlider;
    private readonly SliderField _greeneryBiasSlider;
    private readonly SliderField _lightWarmthSlider;
    private readonly SliderField _brightnessSlider;
    private readonly OptionButton _skyPresetOption;
    private readonly LineEdit _skyIdEdit;
    private readonly RgbColorEditor _sunColorEditor;
    private readonly LineEdit _sunDirXEdit;
    private readonly LineEdit _sunDirYEdit;
    private readonly LineEdit _sunDirZEdit;
    private readonly RgbColorEditor _ambientColorEditor;
    private readonly RgbColorEditor _fogColorEditor;
    private readonly SliderField _fogDensitySlider;

    // ---- Tab 2: Surfaces & Blending ----
    private readonly VBoxContainer _surfacesTab;
    private readonly OptionButton _roleOption;
    private readonly LineEdit _roleBaseTexEdit;
    private readonly SliderField _roleTexScaleSlider;
    private readonly ColorGradeEditor _roleGradeEditor;
    private readonly Label _layersHeaderLabel;
    private readonly EditorHudButton _addLayerBtn;
    private readonly VBoxContainer _layersListBox;
    private readonly List<OverlayLayerCardView> _layerCardViews = new();
    private readonly Label _layersEmptyHint;

    // ---- Tab 3: Kit Pieces ----
    private readonly VBoxContainer _kitTab;
    private readonly Label _kitHeaderLabel;
    private readonly EditorHudButton _addRuleBtn;
    private readonly EditorHudButton _clampFairBtn;
    private readonly ScrollContainer _kitListScroll;
    private readonly VBoxContainer _kitListBox;
    private readonly List<KitRuleRowView> _kitRowViews = new();
    private readonly PanelContainer _kitDetailCard;
    private readonly VBoxContainer _kitDetailBox;
    private readonly Label _kitEmptyHint;

    private readonly LineEdit _ruleIdEdit;
    private readonly OptionButton _ruleKindOption;
    private readonly OptionButton _ruleProfileOption;
    private readonly OptionButton _ruleTargetOption;
    private readonly OptionButton _ruleMatRoleOption;
    private readonly OptionButton _ruleSecRoleOption;
    private readonly CheckBox _ruleFairClampCheck;
    private readonly Label _ruleFairLimitLabel;
    private readonly SliderField _ruleReliefSlider;
    private readonly LineEdit _ruleWidthEdit;
    private readonly LineEdit _ruleHeightEdit;
    private readonly LineEdit _ruleSpacingEdit;
    private readonly LineEdit _ruleMinSpanEdit;
    private readonly LineEdit _ruleMaxSpanEdit;
    private readonly LineEdit _ruleMinHeightEdit;
    private readonly SliderField _ruleDensitySlider;
    private readonly OptionButton _ruleDialOption;
    private readonly SliderField _ruleDialSensSlider;
    private readonly CheckBox _ruleSoftCheck;
    private readonly CheckBox _ruleEmitsLightCheck;
    private readonly VBoxContainer _ruleLightBox;
    private readonly RgbColorEditor _ruleLightColorEditor;
    private readonly SliderField _ruleLightIntensitySlider;
    private readonly SliderField _ruleLightRadiusSlider;
    private readonly LineEdit _ruleReasonEdit;

    // ---- Tab 4: Preview & Save ----
    private readonly VBoxContainer _previewTab;
    private readonly EditorHudChip _previewValidationChip;
    private readonly EditorHudButton _previewFixReliefBtn;
    private readonly Label _previewSummaryLabel;
    private readonly ScrollContainer _diagScroll;
    private readonly VBoxContainer _diagListBox;
    private readonly EditorHudButton _previewUndoBtn;
    private readonly EditorHudButton _previewRedoBtn;
    private readonly EditorHudButton _previewApplyBtn;
    private readonly Label _savePathLabel;
    private readonly EditorHudButton _previewSaveBtn;
    private readonly Label _saveFeedbackLabel;
    private readonly CheckBox _showSourceCheck;
    private readonly TextEdit _sourcePreviewEdit;

    // ---- Footer bar ----
    private readonly HBoxContainer _footerRow;
    private readonly EditorHudButton _footerUndoBtn;
    private readonly EditorHudButton _footerRedoBtn;
    private readonly CheckBox _livePreviewCheck;
    private readonly EditorHudButton _footerApplyBtn;
    private readonly EditorHudButton _footerSaveBtn;

    // ---- Active editing state ----
    private string _activeTab = TabStyle;
    private string? _userThemesDirectoryOverride;
    private int _selectedVariantIndex;
    private SurfaceRole _selectedRole = SurfaceRole.WallMain;
    private int _selectedRuleIndex = -1;
    private bool _syncingUi;
    private bool _livePreviewEnabled = true;
    private string _lastSaveFeedback = string.Empty;
    private EditorTone _lastSaveFeedbackTone = EditorTone.Neutral;

    public EditorStyleEditorPanel()
    {
        PanelId = "editor.decor.style_editor";
        Name = "EditorStyleEditorPanel";
        Visible = false;

        AnchorLeft = 0.5f;
        AnchorRight = 0.5f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        GrowHorizontal = GrowDirection.Both;
        GrowVertical = GrowDirection.End;

        SetRaised(true);
        ConfigureHeader("Style Editor", EditorIconId.WorkspaceDecorate, collapsible: false, closable: true, onClose: Close);

        // ---- Top Tab Strip + Live Validation Status Badge ----
        _topBarRow = new HBoxContainer { Name = "TopBarRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_topBarRow);

        _tabStrip = new EditorSegmentedControl
        {
            Name = "TabStrip",
            ItemRole = EditorButtonRole.UnderlineTab,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            HudScale = HudScale,
        };
        _tabStrip.SetItems(new[]
        {
            new EditorSegmentItem(TabStyle, "Style & Variant", EditorIconId.WorkspaceDecorate, Tooltip: "Metadata, variants, colour grading, sky & lighting"),
            new EditorSegmentItem(TabSurfaces, "Surfaces", EditorIconId.ToolPaint, Tooltip: "Role materials, colour grades & weathering/plant-growth layers"),
            new EditorSegmentItem(TabKit, "Kit Pieces", EditorIconId.ToolBrush, Tooltip: "Architectural sweeps, modules, props & light rules"),
            new EditorSegmentItem(TabPreview, "Preview & Save", EditorIconId.ActionSave, Tooltip: "Live validation diagnostics, preview & save .vtheme"),
        });
        _tabStrip.Select(TabStyle, notify: false);
        _tabStrip.SelectionChanged += OnTabChanged;
        _topBarRow.AddChild(_tabStrip);

        _statusChip = new EditorHudChip(
            text: "Valid",
            tone: EditorTone.Good,
            icon: EditorIconId.StatusOk,
            onClick: () => SelectTab(TabPreview),
            filled: true,
            scale: HudScale)
        {
            Name = "ValidationChip",
            TooltipText = "Click to inspect validation diagnostics & save",
        };
        _topBarRow.AddChild(_statusChip);

        // ---- Scrollable Tab Content Area ----
        _tabScroll = new ScrollContainer
        {
            Name = "TabScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        Body.AddChild(_tabScroll);

        _tabContentHost = new VBoxContainer
        {
            Name = "TabContentHost",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _tabScroll.AddChild(_tabContentHost);

        // =========================================================================
        //  Tab 1: Style & Variant
        // =========================================================================
        _styleTab = new VBoxContainer { Name = "StyleTab", SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _tabContentHost.AddChild(_styleTab);

        _styleTab.AddChild(MakeSectionHeader("Style Metadata"));

        var metaGrid = MakeTwoColumnGrid();
        _styleTab.AddChild(metaGrid);

        metaGrid.AddChild(MakeCaption("Display Name"));
        _displayNameEdit = MakeLineEdit("My Custom Style");
        _displayNameEdit.TextChanged += text => EditSession(s => s.SetMetadata(displayName: text, coalesceKey: "meta.name"));
        metaGrid.AddChild(_displayNameEdit);

        metaGrid.AddChild(MakeCaption("Style ID"));
        var idRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _themeIdEdit = MakeLineEdit("custom_style");
        _themeIdEdit.TextChanged += text => EditSession(s => s.SetThemeId(text, sanitize: false, coalesceKey: "meta.id"));
        idRow.AddChild(_themeIdEdit);
        _sanitizeIdBtn = new EditorHudButton("Sanitize", compact: true, scale: HudScale)
        {
            TooltipText = "Normalize ID to lowercase [a-z0-9_]+",
        };
        _sanitizeIdBtn.Pressed += () => EditSession(s => s.SetThemeId(_themeIdEdit.Text, sanitize: true));
        idRow.AddChild(_sanitizeIdBtn);
        metaGrid.AddChild(idRow);

        metaGrid.AddChild(MakeCaption("Category"));
        _categoryOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        foreach (DecorThemeCategory cat in DecorThemeEditorSession.AllCategories)
            _categoryOption.AddItem(cat.ToString());
        _categoryOption.ItemSelected += idx =>
        {
            if (!_syncingUi && idx >= 0 && idx < DecorThemeEditorSession.AllCategories.Count)
                EditSession(s => s.SetMetadata(category: DecorThemeEditorSession.AllCategories[(int)idx]));
        };
        metaGrid.AddChild(_categoryOption);

        metaGrid.AddChild(MakeCaption("Search Tags"));
        _tagsEdit = MakeLineEdit("stone, gothic, custom");
        _tagsEdit.TextChanged += text => EditSession(s => s.SetTagsFromText(text, coalesceKey: "meta.tags"));
        metaGrid.AddChild(_tagsEdit);

        metaGrid.AddChild(MakeCaption("Description"));
        _descriptionEdit = MakeLineEdit("Short description shown in the Decorate style gallery");
        _descriptionEdit.TextChanged += text => EditSession(s => s.SetMetadata(description: text, coalesceKey: "meta.desc"));
        metaGrid.AddChild(_descriptionEdit);

        var keepRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _styleTab.AddChild(keepRow);
        _keepCollisionCheck = MakeCheckBox("Keep collision (locked)", true, disabled: true);
        _keepCollisionCheck.TooltipText = "Fairness rule: decoration never alters walkable collision.";
        keepRow.AddChild(_keepCollisionCheck);
        _keepItemsCheck = MakeCheckBox("Keep items", true);
        _keepItemsCheck.Toggled += on => EditSession(s => s.SetGameplayKeep(keepItems: on));
        keepRow.AddChild(_keepItemsCheck);
        _keepCustomTexCheck = MakeCheckBox("Keep map textures", false);
        _keepCustomTexCheck.Toggled += on => EditSession(s => s.SetGameplayKeep(keepCustomTextures: on));
        keepRow.AddChild(_keepCustomTexCheck);
        _keepCustomLightsCheck = MakeCheckBox("Keep map lights", false);
        _keepCustomLightsCheck.Toggled += on => EditSession(s => s.SetGameplayKeep(keepCustomLights: on));
        keepRow.AddChild(_keepCustomLightsCheck);

        _styleTab.AddChild(new HSeparator());
        _styleTab.AddChild(MakeSectionHeader("Variant & Colour Grading"));

        var variantPickerRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _styleTab.AddChild(variantPickerRow);
        _variantOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        _variantOption.ItemSelected += idx =>
        {
            if (_syncingUi) return;
            _selectedVariantIndex = (int)idx;
            RefreshVariantControls();
        };
        variantPickerRow.AddChild(_variantOption);

        _addVariantBtn = new EditorHudButton("Add", EditorIconId.ModeCreate, compact: true, scale: HudScale)
        {
            TooltipText = "Add a new variant",
        };
        _addVariantBtn.Pressed += OnAddVariantPressed;
        variantPickerRow.AddChild(_addVariantBtn);

        _dupVariantBtn = new EditorHudButton("Dup", EditorIconId.ActionCopy, compact: true, scale: HudScale)
        {
            TooltipText = "Duplicate the selected variant",
        };
        _dupVariantBtn.Pressed += OnDuplicateVariantPressed;
        variantPickerRow.AddChild(_dupVariantBtn);

        _removeVariantBtn = new EditorHudButton("Del", EditorIconId.ActionDelete, compact: true, scale: HudScale)
        {
            TooltipText = "Delete the selected variant (at least one variant is required)",
        };
        _removeVariantBtn.Pressed += OnRemoveVariantPressed;
        variantPickerRow.AddChild(_removeVariantBtn);

        var varNameGrid = MakeTwoColumnGrid();
        _styleTab.AddChild(varNameGrid);
        varNameGrid.AddChild(MakeCaption("Variant Name"));
        _variantNameEdit = MakeLineEdit("Default");
        _variantNameEdit.TextChanged += text => EditSelectedVariant((s, idx, v) =>
            s.RenameVariant(idx, v.Id, text, sanitizeId: false, coalesceKey: "var.name"));
        varNameGrid.AddChild(_variantNameEdit);

        varNameGrid.AddChild(MakeCaption("Variant ID"));
        _variantIdEdit = MakeLineEdit("default");
        _variantIdEdit.TextChanged += text => EditSelectedVariant((s, idx, v) =>
            s.RenameVariant(idx, text, v.DisplayName, sanitizeId: false, coalesceKey: "var.id"));
        varNameGrid.AddChild(_variantIdEdit);

        _variantGradeEditor = new ColorGradeEditor(
            "Variant Colour Grade",
            HudScale,
            onChanged: (grade, coalesce) => EditSelectedVariant((s, idx, _) =>
                s.SetVariantColorGrade(idx, grade, coalesce ? "var.grade" : null)),
            onDragEnded: () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_variantGradeEditor.Root);

        _styleTab.AddChild(new HSeparator());
        _styleTab.AddChild(MakeSectionHeader("Weathering, Lighting, Sky & Fog"));

        _dirtBiasSlider = new SliderField("Dirt / Grime Bias", 0f, 3f, 0.05f, "0.00",
            v => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, dirtBias: v, coalesceKey: "var.dirt")),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_dirtBiasSlider.Row);

        _wearBiasSlider = new SliderField("Wear / Rust Bias", 0f, 3f, 0.05f, "0.00",
            v => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, wearBias: v, coalesceKey: "var.wear")),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_wearBiasSlider.Row);

        _greeneryBiasSlider = new SliderField("Greenery / Moss Bias", 0f, 3f, 0.05f, "0.00",
            v => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, greeneryBias: v, coalesceKey: "var.green")),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_greeneryBiasSlider.Row);

        _lightWarmthSlider = new SliderField("Light Warmth", -1f, 1f, 0.05f, "+0.00;-0.00;0.00",
            v => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, lightWarmth: v, coalesceKey: "var.warmth")),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_lightWarmthSlider.Row);

        _brightnessSlider = new SliderField("Light Brightness", 0.2f, 2.5f, 0.05f, "0.00",
            v => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, brightness: v, coalesceKey: "var.bright")),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_brightnessSlider.Row);

        var skyRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _styleTab.AddChild(skyRow);
        skyRow.AddChild(MakeFixedCaption("Skybox", 120f));
        _skyPresetOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        _skyPresetOption.AddItem("(None)");
        foreach (string sky in DecorThemeEditorSession.ShippedSkyIds)
            _skyPresetOption.AddItem(ShortenSkyLabel(sky));
        _skyPresetOption.AddItem("(Custom)");
        _skyPresetOption.ItemSelected += OnSkyPresetSelected;
        skyRow.AddChild(_skyPresetOption);

        _skyIdEdit = MakeLineEdit("textures/skies/calm_sea");
        _skyIdEdit.TextChanged += text => EditSelectedVariant((s, idx, _) =>
            s.UpdateVariantSettings(idx, skyId: text, coalesceKey: "var.sky"));
        skyRow.AddChild(_skyIdEdit);

        _sunColorEditor = new RgbColorEditor("Sun Colour", 2f,
            (rgb, coalesce) => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, sunColor: rgb, coalesceKey: coalesce ? "var.sun" : null)),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_sunColorEditor.Root);

        var sunDirRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _styleTab.AddChild(sunDirRow);
        sunDirRow.AddChild(MakeFixedCaption("Sun Direction", 120f));
        _sunDirXEdit = MakeNumericField("X", OnSunDirectionEdited);
        _sunDirYEdit = MakeNumericField("Y", OnSunDirectionEdited);
        _sunDirZEdit = MakeNumericField("Z", OnSunDirectionEdited);
        sunDirRow.AddChild(_sunDirXEdit);
        sunDirRow.AddChild(_sunDirYEdit);
        sunDirRow.AddChild(_sunDirZEdit);

        _ambientColorEditor = new RgbColorEditor("Ambient Colour", 1.5f,
            (rgb, coalesce) => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, ambientColor: rgb, coalesceKey: coalesce ? "var.amb" : null)),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_ambientColorEditor.Root);

        _fogColorEditor = new RgbColorEditor("Fog Colour", 1.5f,
            (rgb, coalesce) => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, fogColor: rgb, coalesceKey: coalesce ? "var.fogc" : null)),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_fogColorEditor.Root);

        _fogDensitySlider = new SliderField("Fog Density", 0f, 0.05f, 0.0005f, "0.0000",
            v => EditSelectedVariant((s, idx, _) => s.UpdateVariantSettings(idx, fogDensity: v, coalesceKey: "var.fogd")),
            () => Session?.CommitCoalesceGroup());
        _styleTab.AddChild(_fogDensitySlider.Row);

        // =========================================================================
        //  Tab 2: Surfaces & Blending
        // =========================================================================
        _surfacesTab = new VBoxContainer { Name = "SurfacesTab", Visible = false, SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _tabContentHost.AddChild(_surfacesTab);

        var rolePickerRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _surfacesTab.AddChild(rolePickerRow);
        rolePickerRow.AddChild(MakeFixedCaption("Surface Role", 110f));
        _roleOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        foreach (SurfaceRole role in DecorThemeEditorSession.AllSurfaceRoles)
            _roleOption.AddItem(role.ToString());
        _roleOption.Select((int)_selectedRole);
        _roleOption.ItemSelected += idx =>
        {
            if (_syncingUi) return;
            if (idx >= 0 && idx < DecorThemeEditorSession.AllSurfaceRoles.Count)
            {
                _selectedRole = DecorThemeEditorSession.AllSurfaceRoles[(int)idx];
                RefreshSurfaceRoleControls();
            }
        };
        rolePickerRow.AddChild(_roleOption);

        _surfacesTab.AddChild(MakeSectionHeader("Base Material"));

        var baseTexRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _surfacesTab.AddChild(baseTexRow);
        baseTexRow.AddChild(MakeFixedCaption("Base Texture", 110f));
        _roleBaseTexEdit = MakeLineEdit("textures/stein1x/wall/wall_cement01");
        _roleBaseTexEdit.TextChanged += text => EditSession(s =>
            s.SetRoleMaterial(_selectedRole, baseTexture: text, coalesceKey: "role.tex"));
        baseTexRow.AddChild(_roleBaseTexEdit);

        _roleTexScaleSlider = new SliderField("Texture Scale", 0.25f, 4f, 0.05f, "0.00",
            v => EditSession(s => s.SetRoleMaterial(_selectedRole, texScale: v, coalesceKey: "role.scale")),
            () => Session?.CommitCoalesceGroup());
        _surfacesTab.AddChild(_roleTexScaleSlider.Row);

        _roleGradeEditor = new ColorGradeEditor(
            "Base Colour Grade",
            HudScale,
            onChanged: (grade, coalesce) => EditSession(s =>
                s.SetRoleMaterial(_selectedRole, baseGrade: grade, coalesceKey: coalesce ? "role.grade" : null)),
            onDragEnded: () => Session?.CommitCoalesceGroup());
        _surfacesTab.AddChild(_roleGradeEditor.Root);

        _surfacesTab.AddChild(new HSeparator());

        var layerTopRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _surfacesTab.AddChild(layerTopRow);
        _layersHeaderLabel = MakeSectionHeader("Weathering & Plant Growth Layers (0 / 3)");
        _layersHeaderLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        layerTopRow.AddChild(_layersHeaderLabel);

        _addLayerBtn = new EditorHudButton("Add Layer", EditorIconId.ModeCreate, compact: true, scale: HudScale)
        {
            TooltipText = "Add a weathering or plant-growth blend layer (up to 3 per role)",
        };
        _addLayerBtn.Pressed += () => EditSession(s => s.AddOverlayLayer(_selectedRole));
        layerTopRow.AddChild(_addLayerBtn);

        _layersListBox = new VBoxContainer { Name = "LayersList", SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _surfacesTab.AddChild(_layersListBox);

        _layersEmptyHint = MakeCaption("No weathering or plant-growth overlays on this role. Click 'Add Layer' to blend dirt, wear, moss, or vines.");
        _layersEmptyHint.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _surfacesTab.AddChild(_layersEmptyHint);

        // =========================================================================
        //  Tab 3: Kit Pieces
        // =========================================================================
        _kitTab = new VBoxContainer { Name = "KitTab", Visible = false, SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _tabContentHost.AddChild(_kitTab);

        var kitTopRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _kitTab.AddChild(kitTopRow);
        _kitHeaderLabel = MakeSectionHeader("Kit Rules (0)");
        _kitHeaderLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        kitTopRow.AddChild(_kitHeaderLabel);

        _clampFairBtn = new EditorHudButton("Clamp Fair", EditorIconId.StatusWarning, compact: true, scale: HudScale)
        {
            TooltipText = "Clamp all kit rule relief depths to fairness bounds (<=8u low / <=24u high)",
            Visible = false,
        };
        _clampFairBtn.Pressed += () => EditSession(s => s.ClampAllKitRulesToFairness());
        kitTopRow.AddChild(_clampFairBtn);

        _addRuleBtn = new EditorHudButton("Add Rule", EditorIconId.ModeCreate, compact: true, scale: HudScale)
        {
            TooltipText = "Add a new architectural kit placement rule",
        };
        _addRuleBtn.Pressed += OnAddRulePressed;
        kitTopRow.AddChild(_addRuleBtn);

        _kitListScroll = new ScrollContainer
        {
            Name = "KitListScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 130f),
        };
        _kitTab.AddChild(_kitListScroll);

        _kitListBox = new VBoxContainer { Name = "KitListBox", SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _kitListScroll.AddChild(_kitListBox);

        _kitEmptyHint = MakeCaption("No kit rules yet — click 'Add Rule' to add sweeps, modules, props, lights, or foliage.");
        _kitTab.AddChild(_kitEmptyHint);

        _kitDetailCard = new PanelContainer { Name = "KitDetailCard", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _kitTab.AddChild(_kitDetailCard);

        _kitDetailBox = new VBoxContainer { Name = "KitDetailBox", SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _kitDetailCard.AddChild(_kitDetailBox);

        _ruleFairClampCheck = MakeCheckBox("Clamp relief to fairness limit", true);

        var ruleGrid = MakeTwoColumnGrid();
        _kitDetailBox.AddChild(ruleGrid);

        ruleGrid.AddChild(MakeCaption("Rule ID"));
        _ruleIdEdit = MakeLineEdit("custom_rule_1");
        _ruleIdEdit.TextChanged += text => EditSelectedRule((s, idx) =>
            s.UpdateKitRule(idx, ruleId: text, clampReliefToFairness: _ruleFairClampCheck.ButtonPressed, coalesceKey: "rule.id"));
        ruleGrid.AddChild(_ruleIdEdit);

        ruleGrid.AddChild(MakeCaption("Kind"));
        _ruleKindOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        foreach (DecorKitRuleKind kind in DecorThemeEditorSession.AllKitRuleKinds)
            _ruleKindOption.AddItem(kind.ToString());
        _ruleKindOption.ItemSelected += idx =>
        {
            if (!_syncingUi && idx >= 0 && idx < DecorThemeEditorSession.AllKitRuleKinds.Count)
                EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, kind: DecorThemeEditorSession.AllKitRuleKinds[(int)idx],
                    clampReliefToFairness: _ruleFairClampCheck.ButtonPressed));
        };
        ruleGrid.AddChild(_ruleKindOption);

        ruleGrid.AddChild(MakeCaption("Profile / Module"));
        _ruleProfileOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        _ruleProfileOption.ItemSelected += idx =>
        {
            if (!_syncingUi && idx >= 0 && idx < _ruleProfileOption.ItemCount)
                EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, profileOrModuleId: _ruleProfileOption.GetItemText((int)idx),
                    clampReliefToFairness: _ruleFairClampCheck.ButtonPressed));
        };
        ruleGrid.AddChild(_ruleProfileOption);

        ruleGrid.AddChild(MakeCaption("Target Class"));
        _ruleTargetOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        foreach (DecorTargetClass tc in DecorThemeEditorSession.AllTargetClasses)
            _ruleTargetOption.AddItem(tc.ToString());
        _ruleTargetOption.ItemSelected += idx =>
        {
            if (!_syncingUi && idx >= 0 && idx < DecorThemeEditorSession.AllTargetClasses.Count)
                EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, targetClass: DecorThemeEditorSession.AllTargetClasses[(int)idx],
                    clampReliefToFairness: _ruleFairClampCheck.ButtonPressed));
        };
        ruleGrid.AddChild(_ruleTargetOption);

        ruleGrid.AddChild(MakeCaption("Material Role"));
        _ruleMatRoleOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        foreach (SurfaceRole role in DecorThemeEditorSession.AllSurfaceRoles)
            _ruleMatRoleOption.AddItem(role.ToString());
        _ruleMatRoleOption.ItemSelected += idx =>
        {
            if (!_syncingUi && idx >= 0 && idx < DecorThemeEditorSession.AllSurfaceRoles.Count)
                EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, materialRole: DecorThemeEditorSession.AllSurfaceRoles[(int)idx],
                    clampReliefToFairness: _ruleFairClampCheck.ButtonPressed));
        };
        ruleGrid.AddChild(_ruleMatRoleOption);

        ruleGrid.AddChild(MakeCaption("Secondary Role"));
        _ruleSecRoleOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        foreach (SurfaceRole role in DecorThemeEditorSession.AllSurfaceRoles)
            _ruleSecRoleOption.AddItem(role.ToString());
        _ruleSecRoleOption.ItemSelected += idx =>
        {
            if (!_syncingUi && idx >= 0 && idx < DecorThemeEditorSession.AllSurfaceRoles.Count)
                EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, secondaryRole: DecorThemeEditorSession.AllSurfaceRoles[(int)idx],
                    clampReliefToFairness: _ruleFairClampCheck.ButtonPressed));
        };
        ruleGrid.AddChild(_ruleSecRoleOption);

        var fairRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _kitDetailBox.AddChild(fairRow);
        fairRow.AddChild(_ruleFairClampCheck);
        _ruleFairLimitLabel = MakeCaption("Fair max: 8u");
        _ruleFairLimitLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _ruleFairLimitLabel.HorizontalAlignment = HorizontalAlignment.Right;
        fairRow.AddChild(_ruleFairLimitLabel);

        _ruleReliefSlider = new SliderField("Relief Depth (u)", 0f, DecorThemeValidator.MaxSanityReliefDepth, 0.5f, "0.0",
            v => EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, reliefDepth: v,
                clampReliefToFairness: _ruleFairClampCheck.ButtonPressed, coalesceKey: "rule.relief")),
            () => Session?.CommitCoalesceGroup());
        _kitDetailBox.AddChild(_ruleReliefSlider.Row);

        var dimsRow1 = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _kitDetailBox.AddChild(dimsRow1);
        _ruleWidthEdit = MakeLabeledNumeric(dimsRow1, "W", OnRuleDimensionsEdited);
        _ruleHeightEdit = MakeLabeledNumeric(dimsRow1, "H", OnRuleDimensionsEdited);
        _ruleSpacingEdit = MakeLabeledNumeric(dimsRow1, "Spacing", OnRuleDimensionsEdited);

        var dimsRow2 = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _kitDetailBox.AddChild(dimsRow2);
        _ruleMinSpanEdit = MakeLabeledNumeric(dimsRow2, "MinSpan", OnRuleDimensionsEdited);
        _ruleMaxSpanEdit = MakeLabeledNumeric(dimsRow2, "MaxSpan", OnRuleDimensionsEdited);
        _ruleMinHeightEdit = MakeLabeledNumeric(dimsRow2, "MinZ", OnRuleDimensionsEdited);

        _ruleDensitySlider = new SliderField("Density Weight", 0f, 3f, 0.05f, "0.00",
            v => EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, densityWeight: v,
                clampReliefToFairness: _ruleFairClampCheck.ButtonPressed, coalesceKey: "rule.density")),
            () => Session?.CommitCoalesceGroup());
        _kitDetailBox.AddChild(_ruleDensitySlider.Row);

        var dialRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _kitDetailBox.AddChild(dialRow);
        dialRow.AddChild(MakeFixedCaption("Scale Dial", 120f));
        _ruleDialOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
        foreach (DecorDialKind dial in DecorThemeEditorSession.AllDialKinds)
            _ruleDialOption.AddItem(dial.ToString());
        _ruleDialOption.ItemSelected += idx =>
        {
            if (!_syncingUi && idx >= 0 && idx < DecorThemeEditorSession.AllDialKinds.Count)
                EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, scaleDial: DecorThemeEditorSession.AllDialKinds[(int)idx],
                    clampReliefToFairness: _ruleFairClampCheck.ButtonPressed));
        };
        dialRow.AddChild(_ruleDialOption);

        _ruleDialSensSlider = new SliderField("Dial Sensitivity", 0f, 2.5f, 0.05f, "0.00",
            v => EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, dialSensitivity: v,
                clampReliefToFairness: _ruleFairClampCheck.ButtonPressed, coalesceKey: "rule.dialsens")),
            () => Session?.CommitCoalesceGroup());
        _kitDetailBox.AddChild(_ruleDialSensSlider.Row);

        var flagsRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _kitDetailBox.AddChild(flagsRow);
        _ruleSoftCheck = MakeCheckBox("Soft piece (non-blocking foliage / banner)", false);
        _ruleSoftCheck.Toggled += on => EditSelectedRule((s, rIdx) =>
            s.UpdateKitRule(rIdx, softPiece: on, clampReliefToFairness: _ruleFairClampCheck.ButtonPressed));
        flagsRow.AddChild(_ruleSoftCheck);

        _ruleEmitsLightCheck = MakeCheckBox("Emits light", false);
        _ruleEmitsLightCheck.Toggled += on => EditSelectedRule((s, rIdx) =>
            s.UpdateKitRule(rIdx, emitsLight: on, clampReliefToFairness: _ruleFairClampCheck.ButtonPressed));
        flagsRow.AddChild(_ruleEmitsLightCheck);

        _ruleLightBox = new VBoxContainer { Name = "RuleLightBox", Visible = false, MouseFilter = MouseFilterEnum.Ignore };
        _kitDetailBox.AddChild(_ruleLightBox);
        _ruleLightColorEditor = new RgbColorEditor("Light Colour", 2f,
            (rgb, coalesce) => EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, lightColor: rgb,
                clampReliefToFairness: _ruleFairClampCheck.ButtonPressed, coalesceKey: coalesce ? "rule.lcol" : null)),
            () => Session?.CommitCoalesceGroup());
        _ruleLightBox.AddChild(_ruleLightColorEditor.Root);

        _ruleLightIntensitySlider = new SliderField("Light Intensity", 0.1f, 5f, 0.05f, "0.00",
            v => EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, lightIntensity: v,
                clampReliefToFairness: _ruleFairClampCheck.ButtonPressed, coalesceKey: "rule.lint")),
            () => Session?.CommitCoalesceGroup());
        _ruleLightBox.AddChild(_ruleLightIntensitySlider.Row);

        _ruleLightRadiusSlider = new SliderField("Light Radius (u)", 32f, 1024f, 8f, "0",
            v => EditSelectedRule((s, rIdx) => s.UpdateKitRule(rIdx, lightRadius: v,
                clampReliefToFairness: _ruleFairClampCheck.ButtonPressed, coalesceKey: "rule.lrad")),
            () => Session?.CommitCoalesceGroup());
        _ruleLightBox.AddChild(_ruleLightRadiusSlider.Row);

        var reasonRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _kitDetailBox.AddChild(reasonRow);
        reasonRow.AddChild(MakeFixedCaption("Plain Reason", 120f));
        _ruleReasonEdit = MakeLineEdit("Plain-language reason shown in 'Why is this here' (D16)");
        _ruleReasonEdit.TextChanged += text => EditSelectedRule((s, rIdx) =>
            s.UpdateKitRule(rIdx, plainReason: text, clampReliefToFairness: _ruleFairClampCheck.ButtonPressed, coalesceKey: "rule.reason"));
        reasonRow.AddChild(_ruleReasonEdit);

        // =========================================================================
        //  Tab 4: Preview & Save
        // =========================================================================
        _previewTab = new VBoxContainer { Name = "PreviewTab", Visible = false, SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _tabContentHost.AddChild(_previewTab);

        var valHeaderRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _previewTab.AddChild(valHeaderRow);
        _previewValidationChip = new EditorHudChip("Valid — Ready to Save", EditorTone.Good, EditorIconId.StatusOk, filled: true, scale: HudScale);
        valHeaderRow.AddChild(_previewValidationChip);

        _previewFixReliefBtn = new EditorHudButton("Clamp Relief Fair", EditorIconId.StatusWarning, compact: true, scale: HudScale)
        {
            Visible = false,
            TooltipText = "Clamp every kit rule relief depth into fairness bounds",
        };
        _previewFixReliefBtn.Pressed += () => EditSession(s => s.ClampAllKitRulesToFairness());
        valHeaderRow.AddChild(_previewFixReliefBtn);

        _previewSummaryLabel = MakeCaption(string.Empty);
        _previewTab.AddChild(_previewSummaryLabel);

        _diagScroll = new ScrollContainer
        {
            Name = "DiagnosticsScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 140f),
        };
        _previewTab.AddChild(_diagScroll);

        _diagListBox = new VBoxContainer { Name = "DiagnosticsList", SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        _diagScroll.AddChild(_diagListBox);

        _previewTab.AddChild(new HSeparator());

        var previewActionRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _previewTab.AddChild(previewActionRow);

        _previewUndoBtn = new EditorHudButton("Undo Draft", EditorIconId.ActionUndo, compact: true, scale: HudScale);
        _previewUndoBtn.Pressed += OnUndoPressed;
        previewActionRow.AddChild(_previewUndoBtn);

        _previewRedoBtn = new EditorHudButton("Redo Draft", EditorIconId.ActionRedo, compact: true, scale: HudScale);
        _previewRedoBtn.Pressed += OnRedoPressed;
        previewActionRow.AddChild(_previewRedoBtn);

        _previewApplyBtn = new EditorHudButton("Apply Live Preview", EditorIconId.WorkspaceDecorate, compact: true, scale: HudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Push current draft to the Decorate viewport immediately",
        };
        _previewApplyBtn.Pressed += EmitLivePreviewNow;
        previewActionRow.AddChild(_previewApplyBtn);

        _previewTab.AddChild(new HSeparator());
        _previewTab.AddChild(MakeSectionHeader("Save to User Themes"));

        _savePathLabel = MakeCaption("decor/themes/custom_style.vtheme");
        _savePathLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _previewTab.AddChild(_savePathLabel);

        _previewSaveBtn = new EditorHudButton("Save to decor/themes/custom_style.vtheme", EditorIconId.ActionSave, compact: false, scale: HudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _previewSaveBtn.Pressed += OnSavePressed;
        _previewTab.AddChild(_previewSaveBtn);

        _saveFeedbackLabel = MakeCaption(string.Empty);
        _saveFeedbackLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _previewTab.AddChild(_saveFeedbackLabel);

        _sourcePreviewEdit = new TextEdit
        {
            Name = "VthemeSourcePreview",
            Editable = false,
            Visible = false,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 180f),
        };

        _showSourceCheck = MakeCheckBox("Show generated .vtheme text", false);
        _showSourceCheck.Toggled += on =>
        {
            _sourcePreviewEdit.Visible = on;
            if (on && Session is not null)
                _sourcePreviewEdit.Text = Session.SerializeDraft();
        };
        _previewTab.AddChild(_showSourceCheck);
        _previewTab.AddChild(_sourcePreviewEdit);

        // =========================================================================
        //  Persistent Footer Bar
        // =========================================================================
        Body.AddChild(new HSeparator());

        _footerRow = new HBoxContainer { Name = "FooterRow", MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_footerRow);

        _footerUndoBtn = new EditorHudButton("Undo", EditorIconId.ActionUndo, compact: true, scale: HudScale);
        _footerUndoBtn.Pressed += OnUndoPressed;
        _footerRow.AddChild(_footerUndoBtn);

        _footerRedoBtn = new EditorHudButton("Redo", EditorIconId.ActionRedo, compact: true, scale: HudScale);
        _footerRedoBtn.Pressed += OnRedoPressed;
        _footerRow.AddChild(_footerRedoBtn);

        _livePreviewCheck = MakeCheckBox("Live", true);
        _livePreviewCheck.TooltipText = "Automatically re-solve the Decorate preview as you drag sliders";
        _livePreviewCheck.Toggled += on =>
        {
            _livePreviewEnabled = on;
            if (on)
                EmitLivePreviewNow();
        };
        _footerRow.AddChild(_livePreviewCheck);

        _footerApplyBtn = new EditorHudButton("Preview", EditorIconId.WorkspaceDecorate, compact: true, scale: HudScale)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Apply current draft to live viewport preview",
        };
        _footerApplyBtn.Pressed += EmitLivePreviewNow;
        _footerRow.AddChild(_footerApplyBtn);

        _footerSaveBtn = new EditorHudButton("Save .vtheme", EditorIconId.ActionSave, compact: true, scale: HudScale)
        {
            Role = EditorButtonRole.Primary,
            IsActive = true,
            TooltipText = "Validate and save draft to user decor/themes/<id>.vtheme",
        };
        _footerSaveBtn.Pressed += OnSavePressed;
        _footerRow.AddChild(_footerSaveBtn);

        _initialized = true;
        ApplyPanelChrome();
    }

    // =============================================================================================
    //  Public API (for Wave 6 EditorDecorateWorkspace & commands)
    // =============================================================================================

    /// <summary>Active Godot-free style editing session, or null when closed.</summary>
    public DecorThemeEditorSession? Session { get; private set; }

    /// <summary>True when the panel is visible with an active draft session.</summary>
    public bool IsOpen => Visible && Session is not null;

    /// <summary>
    /// Target user themes directory (<c>&lt;user gamedir&gt;/decor/themes</c> by default).
    /// Set explicitly to redirect saves in tests or custom installations.
    /// </summary>
    public string UserThemesDirectory
    {
        get => string.IsNullOrWhiteSpace(_userThemesDirectoryOverride)
            ? Path.Combine(UserPaths.GameDir, "decor", "themes")
            : _userThemesDirectoryOverride;
        set => _userThemesDirectoryOverride = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    /// <summary>When true, every draft mutation immediately emits <see cref="ThemeDraftChanged"/>.</summary>
    public bool LivePreviewEnabled
    {
        get => _livePreviewEnabled;
        set
        {
            _livePreviewEnabled = value;
            if (_livePreviewCheck.ButtonPressed != value)
                _livePreviewCheck.SetPressedNoSignal(value);
        }
    }

    /// <summary>Raised whenever the live draft changes (or when the user clicks Apply Live Preview).</summary>
    public event Action<DecorThemePack>? ThemeDraftChanged;

    /// <summary>Raised when the validated draft is saved to disk (<c>pack</c>, <c>savedPath</c>).</summary>
    public event Action<DecorThemePack, string>? ThemeSaved;

    /// <summary>Raised when the panel is closed.</summary>
    public event Action? Closed;

    /// <summary>Open the style editor with a deep editable clone of <paramref name="source"/>.</summary>
    public void OpenClone(
        DecorThemePack source,
        string? newId = null,
        string? newDisplayName = null,
        IReadOnlySet<string>? availableTextures = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        string cloneId = string.IsNullOrWhiteSpace(newId) ? $"{source.Id}_custom" : newId;
        string cloneName = string.IsNullOrWhiteSpace(newDisplayName)
            ? $"{source.DisplayName} (Custom)"
            : newDisplayName;

        AttachSession(DecorThemeEditorSession.CloneFrom(source, cloneId, cloneName, availableTextures));
    }

    /// <summary>Open the style editor with a fresh blank 17-role template.</summary>
    public void OpenBlank(
        string? newId = null,
        string? newDisplayName = null,
        IReadOnlySet<string>? availableTextures = null)
    {
        AttachSession(DecorThemeEditorSession.CreateBlank(
            string.IsNullOrWhiteSpace(newId) ? "custom_style" : newId,
            string.IsNullOrWhiteSpace(newDisplayName) ? "Custom Style" : newDisplayName,
            availableTextures));
    }

    /// <summary>Open an existing custom theme pack in place without renaming it.</summary>
    public void OpenExisting(DecorThemePack existing, IReadOnlySet<string>? availableTextures = null)
    {
        ArgumentNullException.ThrowIfNull(existing);
        AttachSession(DecorThemeEditorSession.EditExisting(existing, availableTextures));
    }

    /// <summary>Close the panel and detach listeners.</summary>
    public void Close()
    {
        if (!Visible && Session is null)
            return;

        if (Session is not null)
        {
            Session.DraftChanged -= OnSessionDraftChanged;
            Session = null;
        }

        Visible = false;
        Closed?.Invoke();
    }

    /// <summary>Programmatically switch the active tab (<c>style</c>, <c>surfaces</c>, <c>kit</c>, <c>preview</c>).</summary>
    public void SelectTab(string tabId)
    {
        _tabStrip.Select(tabId, notify: true);
    }

    /// <summary>Emit <see cref="ThemeDraftChanged"/> immediately with the current draft.</summary>
    public void EmitLivePreviewNow()
    {
        if (Session is not null)
            ThemeDraftChanged?.Invoke(Session.Draft);
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (!IsOpen)
            return;

        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
        {
            GetViewport()?.SetInputAsHandled();
            Close();
        }
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (!_initialized)
            return;

        float s = HudScale;
        float w = EditorHudStyle.Px(BaseWidthPx, s);
        float scrollH = EditorHudStyle.Px(BaseScrollHeightPx, s);

        if (GetViewport() is { } vp)
        {
            Vector2 vpSize = vp.GetVisibleRect().Size;
            if (vpSize.X > 100f)
                w = MathF.Min(w, vpSize.X - EditorHudStyle.Px(32, s));
            if (vpSize.Y > 200f)
                scrollH = MathF.Min(scrollH, vpSize.Y - EditorHudStyle.Px(240, s));
        }

        CustomMinimumSize = new Vector2(w, 0f);
        OffsetLeft = -w * 0.5f;
        OffsetRight = w * 0.5f;
        OffsetTop = EditorHudStyle.Px(TopOffsetPx, s);

        _tabScroll.CustomMinimumSize = new Vector2(0f, MathF.Max(180f, scrollH));
        _kitListScroll.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(130, s));
        _diagScroll.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(140, s));

        int sep = EditorHudStyle.Px(6, s);
        _topBarRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _tabContentHost.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _styleTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _surfacesTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _kitTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _previewTab.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _footerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _layersListBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _kitListBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, s));
        _kitDetailBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        _diagListBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));

        _kitDetailCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: false, padH: 8f, padV: 8f));

        _tabStrip.HudScale = s;
        _statusChip.HudScale = s;
        _previewValidationChip.HudScale = s;

        _sanitizeIdBtn.HudScale = s;
        _addVariantBtn.HudScale = s;
        _dupVariantBtn.HudScale = s;
        _removeVariantBtn.HudScale = s;
        _addLayerBtn.HudScale = s;
        _addRuleBtn.HudScale = s;
        _clampFairBtn.HudScale = s;
        _previewFixReliefBtn.HudScale = s;
        _previewUndoBtn.HudScale = s;
        _previewRedoBtn.HudScale = s;
        _previewApplyBtn.HudScale = s;
        _previewSaveBtn.HudScale = s;
        _footerUndoBtn.HudScale = s;
        _footerRedoBtn.HudScale = s;
        _footerApplyBtn.HudScale = s;
        _footerSaveBtn.HudScale = s;

        _variantGradeEditor.ApplyScale(s);
        _roleGradeEditor.ApplyScale(s);
        for (int i = 0; i < _layerCardViews.Count; i++)
            _layerCardViews[i].ApplyScale(s);
        for (int i = 0; i < _kitRowViews.Count; i++)
            _kitRowViews[i].ApplyScale(s);
    }

    // =============================================================================================
    //  Session Lifecycle & Full UI Sync
    // =============================================================================================

    private void AttachSession(DecorThemeEditorSession session)
    {
        if (Session is not null)
            Session.DraftChanged -= OnSessionDraftChanged;

        Session = session;
        Session.DraftChanged += OnSessionDraftChanged;

        _selectedVariantIndex = 0;
        _selectedRole = SurfaceRole.WallMain;
        _selectedRuleIndex = session.Draft.KitRules.Count > 0 ? 0 : -1;
        _lastSaveFeedback = string.Empty;
        _lastSaveFeedbackTone = EditorTone.Neutral;

        Visible = true;
        SetInteractive(true);
        SelectTab(TabStyle);
        ApplyPanelChrome();
        RefreshAll();

        if (_livePreviewEnabled)
            ThemeDraftChanged?.Invoke(Session.Draft);
    }

    private void OnSessionDraftChanged(DecorThemePack draft)
    {
        RefreshAll();
        if (_livePreviewEnabled)
            ThemeDraftChanged?.Invoke(draft);
    }

    private void OnTabChanged(string tabId)
    {
        _activeTab = tabId;
        _styleTab.Visible = tabId == TabStyle;
        _surfacesTab.Visible = tabId == TabSurfaces;
        _kitTab.Visible = tabId == TabKit;
        _previewTab.Visible = tabId == TabPreview;

        if (tabId == TabPreview && Session is not null)
        {
            RebuildDiagnosticsList(Session.Validation.Diagnostics);
            if (_showSourceCheck.ButtonPressed)
                _sourcePreviewEdit.Text = Session.SerializeDraft();
        }
    }

    private void RefreshAll()
    {
        if (Session is null)
            return;

        _syncingUi = true;
        try
        {
            DecorThemePack d = Session.Draft;
            string dirtyStar = Session.IsDirty ? " *" : string.Empty;
            SetHeaderTitle($"Style Editor — {d.DisplayName}{dirtyStar}");

            RefreshMetadataControls(d);
            RefreshVariantSelectorAndControls(d);
            RefreshSurfaceRoleSelectorAndControls(d);
            RefreshKitListAndDetail(d);
            RefreshValidationAndFooter(d);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void RefreshMetadataControls(DecorThemePack d)
    {
        SetLineEditIfUnfocused(_displayNameEdit, d.DisplayName);
        SetLineEditIfUnfocused(_themeIdEdit, d.Id);
        _sanitizeIdBtn.Visible = !DecorThemeValidator.IsValidIdentifier(d.Id);

        int catIdx = IndexOf(DecorThemeEditorSession.AllCategories, d.Category);
        if (catIdx >= 0)
            _categoryOption.Select(catIdx);

        SetLineEditIfUnfocused(_tagsEdit, string.Join(", ", d.Tags));
        SetLineEditIfUnfocused(_descriptionEdit, d.Description);

        _keepCollisionCheck.SetPressedNoSignal(true);
        _keepItemsCheck.SetPressedNoSignal(d.GameplayKeep.KeepItems);
        _keepCustomTexCheck.SetPressedNoSignal(d.GameplayKeep.KeepCustomTextures);
        _keepCustomLightsCheck.SetPressedNoSignal(d.GameplayKeep.KeepCustomLights);
    }

    private void RefreshVariantSelectorAndControls(DecorThemePack d)
    {
        if (_selectedVariantIndex >= d.Variants.Count)
            _selectedVariantIndex = Math.Max(0, d.Variants.Count - 1);

        _variantOption.Clear();
        for (int i = 0; i < d.Variants.Count; i++)
            _variantOption.AddItem($"{d.Variants[i].DisplayName} ({d.Variants[i].Id})");

        if (d.Variants.Count > 0)
            _variantOption.Select(_selectedVariantIndex);

        _removeVariantBtn.Disabled = d.Variants.Count <= 1;
        RefreshVariantControlsCore(d);
    }

    private void RefreshVariantControls()
    {
        if (Session is null)
            return;
        _syncingUi = true;
        try
        {
            RefreshVariantControlsCore(Session.Draft);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void RefreshVariantControlsCore(DecorThemePack d)
    {
        if (_selectedVariantIndex < 0 || _selectedVariantIndex >= d.Variants.Count)
            return;

        DecorVariantSpec v = d.Variants[_selectedVariantIndex];
        SetLineEditIfUnfocused(_variantNameEdit, v.DisplayName);
        SetLineEditIfUnfocused(_variantIdEdit, v.Id);

        _variantGradeEditor.SetGrade(v.GlobalGrade);
        _dirtBiasSlider.SetValue(v.DirtBias);
        _wearBiasSlider.SetValue(v.WearBias);
        _greeneryBiasSlider.SetValue(v.GreeneryBias);
        _lightWarmthSlider.SetValue(v.LightWarmth);
        _brightnessSlider.SetValue(v.Brightness);

        SetLineEditIfUnfocused(_skyIdEdit, v.SkyId);
        SyncSkyPresetDropdown(v.SkyId);

        _sunColorEditor.SetRgb(v.SunColor);
        SetLineEditIfUnfocused(_sunDirXEdit, FormatFloat(v.SunDirection.X));
        SetLineEditIfUnfocused(_sunDirYEdit, FormatFloat(v.SunDirection.Y));
        SetLineEditIfUnfocused(_sunDirZEdit, FormatFloat(v.SunDirection.Z));

        _ambientColorEditor.SetRgb(v.AmbientColor);
        _fogColorEditor.SetRgb(v.FogColor);
        _fogDensitySlider.SetValue(v.FogDensity);
    }

    private void RefreshSurfaceRoleSelectorAndControls(DecorThemePack d)
    {
        for (int i = 0; i < DecorThemeEditorSession.AllSurfaceRoles.Count; i++)
        {
            SurfaceRole role = DecorThemeEditorSession.AllSurfaceRoles[i];
            int layerCount = d.Materials.TryGetValue(role, out DecorRoleMaterialSpec? spec) ? spec.OverlayLayers.Count : 0;
            string label = layerCount > 0 ? $"{role} ({layerCount} layer{(layerCount == 1 ? "" : "s")})" : role.ToString();
            _roleOption.SetItemText(i, label);
        }
        _roleOption.Select((int)_selectedRole);
        RefreshSurfaceRoleControlsCore();
    }

    private void RefreshSurfaceRoleControls()
    {
        if (Session is null)
            return;
        _syncingUi = true;
        try
        {
            RefreshSurfaceRoleControlsCore();
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void RefreshSurfaceRoleControlsCore()
    {
        if (Session is null)
            return;

        DecorRoleMaterialSpec mat = Session.GetRoleMaterial(_selectedRole);
        SetLineEditIfUnfocused(_roleBaseTexEdit, mat.BaseTexture);
        _roleTexScaleSlider.SetValue(mat.TexScale);
        _roleGradeEditor.SetGrade(mat.BaseGrade);

        int count = mat.OverlayLayers.Count;
        _layersHeaderLabel.Text = $"Weathering & Plant Growth Layers ({count} / {DecorRoleMaterialSpec.MaxOverlayLayers})";
        _addLayerBtn.Disabled = count >= DecorRoleMaterialSpec.MaxOverlayLayers;

        SyncOverlayLayerCards(mat.OverlayLayers);
    }

    private void SyncOverlayLayerCards(IReadOnlyList<DecorMaterialLayerSpec> layers)
    {
        _layersEmptyHint.Visible = layers.Count == 0;
        bool addedAny = false;

        while (_layerCardViews.Count < layers.Count)
        {
            var view = new OverlayLayerCardView(this);
            _layersListBox.AddChild(view.Card);
            _layerCardViews.Add(view);
            addedAny = true;
        }

        while (_layerCardViews.Count > layers.Count)
        {
            int last = _layerCardViews.Count - 1;
            OverlayLayerCardView removed = _layerCardViews[last];
            _layerCardViews.RemoveAt(last);
            _layersListBox.RemoveChild(removed.Card);
            removed.Card.QueueFree();
        }

        for (int i = 0; i < layers.Count; i++)
            _layerCardViews[i].Sync(i, layers.Count, layers[i]);

        if (addedAny)
            SyncInteractivity();
    }

    private void RefreshKitListAndDetail(DecorThemePack d)
    {
        _kitHeaderLabel.Text = $"Kit Rules ({d.KitRules.Count})";

        bool hasReliefWarn = HasReliefFairnessDiagnostic();
        _clampFairBtn.Visible = hasReliefWarn;

        if (_selectedRuleIndex >= d.KitRules.Count)
            _selectedRuleIndex = d.KitRules.Count - 1;
        if (_selectedRuleIndex < 0 && d.KitRules.Count > 0)
            _selectedRuleIndex = 0;

        bool addedAny = false;
        while (_kitRowViews.Count < d.KitRules.Count)
        {
            var rowView = new KitRuleRowView(this);
            _kitListBox.AddChild(rowView.Row);
            _kitRowViews.Add(rowView);
            addedAny = true;
        }

        while (_kitRowViews.Count > d.KitRules.Count)
        {
            int last = _kitRowViews.Count - 1;
            KitRuleRowView removed = _kitRowViews[last];
            _kitRowViews.RemoveAt(last);
            _kitListBox.RemoveChild(removed.Row);
            removed.Row.QueueFree();
        }

        for (int i = 0; i < d.KitRules.Count; i++)
            _kitRowViews[i].Sync(i, d.KitRules[i], isSelected: i == _selectedRuleIndex);

        bool hasRule = _selectedRuleIndex >= 0 && _selectedRuleIndex < d.KitRules.Count;
        _kitEmptyHint.Visible = !hasRule;
        _kitDetailCard.Visible = hasRule;

        if (hasRule)
            RefreshSelectedRuleDetailCore(d.KitRules[_selectedRuleIndex]);

        if (addedAny)
            SyncInteractivity();
    }

    private void RefreshSelectedRuleDetailCore(DecorKitRule rule)
    {
        SetLineEditIfUnfocused(_ruleIdEdit, rule.RuleId);

        int kindIdx = IndexOf(DecorThemeEditorSession.AllKitRuleKinds, rule.Kind);
        if (kindIdx >= 0)
            _ruleKindOption.Select(kindIdx);

        // Repopulate Profile/Module picker from DecorKitGeometry for this Kind.
        _ruleProfileOption.Clear();
        IReadOnlyList<string> validIds = DecorThemeEditorSession.GetKnownKitIds(rule.Kind);
        int matchedProfileIdx = -1;
        for (int i = 0; i < validIds.Count; i++)
        {
            _ruleProfileOption.AddItem(validIds[i]);
            if (string.Equals(validIds[i], rule.ProfileOrModuleId, StringComparison.OrdinalIgnoreCase))
                matchedProfileIdx = i;
        }
        if (matchedProfileIdx < 0 && !string.IsNullOrWhiteSpace(rule.ProfileOrModuleId))
        {
            _ruleProfileOption.AddItem(rule.ProfileOrModuleId);
            matchedProfileIdx = _ruleProfileOption.ItemCount - 1;
        }
        if (matchedProfileIdx >= 0)
            _ruleProfileOption.Select(matchedProfileIdx);

        int targetIdx = IndexOf(DecorThemeEditorSession.AllTargetClasses, rule.TargetClass);
        if (targetIdx >= 0)
            _ruleTargetOption.Select(targetIdx);

        int matIdx = IndexOf(DecorThemeEditorSession.AllSurfaceRoles, rule.MaterialRole);
        if (matIdx >= 0)
            _ruleMatRoleOption.Select(matIdx);

        int secIdx = IndexOf(DecorThemeEditorSession.AllSurfaceRoles, rule.SecondaryRole);
        if (secIdx >= 0)
            _ruleSecRoleOption.Select(secIdx);

        float fairMax = DecorThemeEditorSession.MaxFairReliefDepth(rule.Kind, rule.MinHeightAboveFloor, rule.SoftPiece);
        _ruleFairLimitLabel.Text = $"Fair max: {fairMax:0.#}u";
        _ruleReliefSlider.SetValue(rule.ReliefDepth);

        SetLineEditIfUnfocused(_ruleWidthEdit, FormatFloat(rule.Width));
        SetLineEditIfUnfocused(_ruleHeightEdit, FormatFloat(rule.Height));
        SetLineEditIfUnfocused(_ruleSpacingEdit, FormatFloat(rule.Spacing));
        SetLineEditIfUnfocused(_ruleMinSpanEdit, FormatFloat(rule.MinSpan));
        SetLineEditIfUnfocused(_ruleMaxSpanEdit, FormatFloat(rule.MaxSpan));
        SetLineEditIfUnfocused(_ruleMinHeightEdit, FormatFloat(rule.MinHeightAboveFloor));

        _ruleDensitySlider.SetValue(rule.DensityWeight);
        int dialIdx = IndexOf(DecorThemeEditorSession.AllDialKinds, rule.ScaleDial);
        if (dialIdx >= 0)
            _ruleDialOption.Select(dialIdx);
        _ruleDialSensSlider.SetValue(rule.DialSensitivity);

        _ruleSoftCheck.SetPressedNoSignal(rule.SoftPiece);
        _ruleEmitsLightCheck.SetPressedNoSignal(rule.EmitsLight);
        _ruleLightBox.Visible = rule.EmitsLight;
        if (rule.EmitsLight)
        {
            _ruleLightColorEditor.SetRgb(rule.LightColor);
            _ruleLightIntensitySlider.SetValue(rule.LightIntensity);
            _ruleLightRadiusSlider.SetValue(rule.LightRadius);
        }

        SetLineEditIfUnfocused(_ruleReasonEdit, rule.PlainReason);
    }

    private void RefreshValidationAndFooter(DecorThemePack d)
    {
        if (Session is null)
            return;

        int errCount = Session.ValidationErrors.Count;
        int warnCount = Session.ValidationWarnings.Count;

        if (errCount > 0)
        {
            _statusChip.SetText($"{errCount} error{(errCount == 1 ? "" : "s")}");
            _statusChip.SetIcon(EditorIconId.StatusError);
            _statusChip.SetTone(EditorTone.Bad, filled: true);

            _previewValidationChip.SetText($"Invalid — {errCount} error{(errCount == 1 ? "" : "s")}, {warnCount} warning{(warnCount == 1 ? "" : "s")}");
            _previewValidationChip.SetIcon(EditorIconId.StatusError);
            _previewValidationChip.SetTone(EditorTone.Bad, filled: true);
        }
        else if (warnCount > 0)
        {
            _statusChip.SetText($"Valid ({warnCount} warn)");
            _statusChip.SetIcon(EditorIconId.StatusWarning);
            _statusChip.SetTone(EditorTone.Warn, filled: true);

            _previewValidationChip.SetText($"Valid with {warnCount} warning{(warnCount == 1 ? "" : "s")}");
            _previewValidationChip.SetIcon(EditorIconId.StatusWarning);
            _previewValidationChip.SetTone(EditorTone.Warn, filled: true);
        }
        else
        {
            _statusChip.SetText("Valid");
            _statusChip.SetIcon(EditorIconId.StatusOk);
            _statusChip.SetTone(EditorTone.Good, filled: true);

            _previewValidationChip.SetText("Valid — Ready to Save");
            _previewValidationChip.SetIcon(EditorIconId.StatusOk);
            _previewValidationChip.SetTone(EditorTone.Good, filled: true);
        }

        _previewFixReliefBtn.Visible = HasReliefFairnessDiagnostic();

        _previewSummaryLabel.Text =
            $"ID: {d.Id}  ·  {d.Variants.Count} variant{(d.Variants.Count == 1 ? "" : "s")}  ·  " +
            $"{d.Materials.Count} roles  ·  {d.KitRules.Count} kit rules  ·  Rev {Session.Revision}" +
            (Session.IsDirty ? " (unsaved)" : " (saved)");

        if (_activeTab == TabPreview)
            RebuildDiagnosticsList(Session.Validation.Diagnostics);

        // Undo / Redo buttons
        string undoTip = Session.LastUndoDescription is { } u ? $"Undo: {u}" : "Nothing to undo";
        string redoTip = Session.LastRedoDescription is { } r ? $"Redo: {r}" : "Nothing to redo";
        _footerUndoBtn.Disabled = !Session.CanUndo;
        _footerRedoBtn.Disabled = !Session.CanRedo;
        _footerUndoBtn.TooltipText = undoTip;
        _footerRedoBtn.TooltipText = redoTip;
        _previewUndoBtn.Disabled = !Session.CanUndo;
        _previewRedoBtn.Disabled = !Session.CanRedo;
        _previewUndoBtn.TooltipText = undoTip;
        _previewRedoBtn.TooltipText = redoTip;

        // Save button & path
        string fileName = $"{d.Id}{DecorThemeCatalog.FileExtension}";
        string fullTarget = Path.Combine(UserThemesDirectory, fileName);
        _savePathLabel.Text = $"Destination: {fullTarget}";
        _previewSaveBtn.SetLabel($"Save to decor/themes/{fileName}");
        _previewSaveBtn.Disabled = !Session.IsValidToSave;
        _previewSaveBtn.IsActive = Session.IsValidToSave;
        _footerSaveBtn.Disabled = !Session.IsValidToSave;
        _footerSaveBtn.IsActive = Session.IsValidToSave;

        _saveFeedbackLabel.Text = _lastSaveFeedback;
        _saveFeedbackLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.ForTone(_lastSaveFeedbackTone));

        if (_activeTab == TabPreview && _showSourceCheck.ButtonPressed)
            _sourcePreviewEdit.Text = Session.SerializeDraft();
    }

    private void RebuildDiagnosticsList(IReadOnlyList<DecorThemeDiagnostic> diagnostics)
    {
        ClearChildren(_diagListBox);

        if (diagnostics.Count == 0)
        {
            var okLabel = MakeCaption("All validation checks passed — zero errors, zero fairness warnings.");
            okLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Good);
            _diagListBox.AddChild(okLabel);
            return;
        }

        for (int i = 0; i < diagnostics.Count; i++)
        {
            DecorThemeDiagnostic diag = diagnostics[i];
            bool isErr = diag.Severity == DecorDiagnosticSeverity.Error;

            var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, HudScale));

            var badge = new EditorHudChip(
                isErr ? "ERR" : "WARN",
                isErr ? EditorTone.Bad : EditorTone.Warn,
                isErr ? EditorIconId.StatusError : EditorIconId.StatusWarning,
                filled: false,
                scale: HudScale);
            row.AddChild(badge);

            var msg = new Label
            {
                Text = $"[{diag.Code}] {diag.Path}: {diag.Message}",
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            msg.AddThemeColorOverride(EditorHudStyle.PropFontColor, isErr ? EditorHudPalette.Bad : EditorHudPalette.Warn);
            msg.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, HudScale));
            row.AddChild(msg);

            _diagListBox.AddChild(row);
        }
    }

    // =============================================================================================
    //  Event Handlers
    // =============================================================================================

    private void EditSession(Action<DecorThemeEditorSession> action)
    {
        if (_syncingUi || Session is null)
            return;
        action(Session);
    }

    private void EditSelectedVariant(Action<DecorThemeEditorSession, int, DecorVariantSpec> action)
    {
        if (_syncingUi || Session is null)
            return;
        if (_selectedVariantIndex < 0 || _selectedVariantIndex >= Session.Draft.Variants.Count)
            return;
        action(Session, _selectedVariantIndex, Session.Draft.Variants[_selectedVariantIndex]);
    }

    private void EditSelectedRule(Action<DecorThemeEditorSession, int> action)
    {
        if (_syncingUi || Session is null)
            return;
        if (_selectedRuleIndex < 0 || _selectedRuleIndex >= Session.Draft.KitRules.Count)
            return;
        action(Session, _selectedRuleIndex);
    }

    private void OnAddVariantPressed()
    {
        if (Session is null) return;
        int nextNum = Session.Draft.Variants.Count + 1;
        _selectedVariantIndex = Session.AddVariant($"variant_{nextNum}", $"Variant {nextNum}");
    }

    private void OnDuplicateVariantPressed()
    {
        if (Session is null || _selectedVariantIndex < 0 || _selectedVariantIndex >= Session.Draft.Variants.Count)
            return;
        _selectedVariantIndex = Session.DuplicateVariant(_selectedVariantIndex);
    }

    private void OnRemoveVariantPressed()
    {
        if (Session is null) return;
        if (Session.RemoveVariant(_selectedVariantIndex))
            _selectedVariantIndex = Math.Clamp(_selectedVariantIndex, 0, Math.Max(0, Session.Draft.Variants.Count - 1));
    }

    private void OnSkyPresetSelected(long index)
    {
        if (_syncingUi || Session is null)
            return;

        if (index == 0)
        {
            EditSelectedVariant((s, vIdx, _) => s.UpdateVariantSettings(vIdx, skyId: string.Empty));
        }
        else if (index >= 1 && index <= DecorThemeEditorSession.ShippedSkyIds.Count)
        {
            string skyId = DecorThemeEditorSession.ShippedSkyIds[(int)index - 1];
            EditSelectedVariant((s, vIdx, _) => s.UpdateVariantSettings(vIdx, skyId: skyId));
        }
    }

    private void OnSunDirectionEdited()
    {
        if (_syncingUi || Session is null) return;
        if (TryParseFloat(_sunDirXEdit.Text, out float x)
            && TryParseFloat(_sunDirYEdit.Text, out float y)
            && TryParseFloat(_sunDirZEdit.Text, out float z))
        {
            EditSelectedVariant((s, idx, _) =>
                s.UpdateVariantSettings(idx, sunDirection: new NVec3(x, y, z), coalesceKey: "var.sundir"));
        }
    }

    private void OnAddRulePressed()
    {
        if (Session is null) return;
        _selectedRuleIndex = Session.AddKitRule();
    }

    private void OnRuleDimensionsEdited()
    {
        if (_syncingUi || Session is null) return;
        if (TryParseFloat(_ruleWidthEdit.Text, out float w)
            && TryParseFloat(_ruleHeightEdit.Text, out float h)
            && TryParseFloat(_ruleSpacingEdit.Text, out float sp)
            && TryParseFloat(_ruleMinSpanEdit.Text, out float minSp)
            && TryParseFloat(_ruleMaxSpanEdit.Text, out float maxSp)
            && TryParseFloat(_ruleMinHeightEdit.Text, out float minH))
        {
            EditSelectedRule((s, idx) => s.UpdateKitRule(
                idx,
                width: w,
                height: h,
                spacing: sp,
                minSpan: minSp,
                maxSpan: maxSp,
                minHeightAboveFloor: minH,
                clampReliefToFairness: _ruleFairClampCheck.ButtonPressed,
                coalesceKey: "rule.dims"));
        }
    }

    private void OnUndoPressed() => Session?.Undo();
    private void OnRedoPressed() => Session?.Redo();

    private void OnSavePressed()
    {
        if (Session is null)
            return;

        if (Session.TrySaveToDirectory(UserThemesDirectory, out string savedPath, out string error))
        {
            _lastSaveFeedback = $"Saved style '{Session.Draft.DisplayName}' to {savedPath}";
            _lastSaveFeedbackTone = EditorTone.Good;
            RefreshValidationAndFooter(Session.Draft);
            ThemeSaved?.Invoke(Session.Draft, savedPath);
        }
        else
        {
            _lastSaveFeedback = error;
            _lastSaveFeedbackTone = EditorTone.Bad;
            RefreshValidationAndFooter(Session.Draft);
        }
    }

    // =============================================================================================
    //  Small UI Helpers
    // =============================================================================================

    private bool HasReliefFairnessDiagnostic()
    {
        if (Session is null)
            return false;
        IReadOnlyList<DecorThemeDiagnostic> diags = Session.Validation.Diagnostics;
        for (int i = 0; i < diags.Count; i++)
        {
            string code = diags[i].Code;
            if (code is "INVALID_RELIEF_DEPTH" or "RELIEF_EXCEEDS_TOUCH_LIMIT" or "RELIEF_EXCEEDS_HIGH_LIMIT")
                return true;
        }
        return false;
    }

    private void SyncSkyPresetDropdown(string skyId)
    {
        if (string.IsNullOrWhiteSpace(skyId))
        {
            _skyPresetOption.Select(0);
            return;
        }
        for (int i = 0; i < DecorThemeEditorSession.ShippedSkyIds.Count; i++)
        {
            if (string.Equals(DecorThemeEditorSession.ShippedSkyIds[i], skyId, StringComparison.OrdinalIgnoreCase))
            {
                _skyPresetOption.Select(i + 1);
                return;
            }
        }
        _skyPresetOption.Select(_skyPresetOption.ItemCount - 1);
    }

    private static string ShortenSkyLabel(string skyId)
    {
        const string prefix = "textures/skies/";
        return skyId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? skyId[prefix.Length..]
            : skyId;
    }

    private static void SetLineEditIfUnfocused(LineEdit edit, string value)
    {
        if (!edit.HasFocus() && !string.Equals(edit.Text, value, StringComparison.Ordinal))
            edit.Text = value;
    }

    private static string FormatFloat(float v)
        => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static bool TryParseFloat(string text, out float value)
        => float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    private static int IndexOf<T>(IReadOnlyList<T> list, T value)
    {
        var cmp = EqualityComparer<T>.Default;
        for (int i = 0; i < list.Count; i++)
            if (cmp.Equals(list[i], value))
                return i;
        return -1;
    }

    private static void ClearChildren(Node parent)
    {
        while (parent.GetChildCount() > 0)
        {
            Node child = parent.GetChild(0);
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }

    private GridContainer MakeTwoColumnGrid()
    {
        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
        grid.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(8, HudScale));
        grid.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, HudScale));
        return grid;
    }

    private static Label MakeSectionHeader(string text)
    {
        var label = new Label
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            label.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        return label;
    }

    private static Label MakeCaption(string text)
    {
        var label = new Label
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        return label;
    }

    private static Label MakeFixedCaption(string text, float width)
    {
        Label label = MakeCaption(text);
        label.CustomMinimumSize = new Vector2(width, 0f);
        return label;
    }

    private static LineEdit MakeLineEdit(string placeholder) => new()
    {
        PlaceholderText = placeholder,
        SizeFlagsHorizontal = SizeFlags.ExpandFill,
    };

    private static CheckBox MakeCheckBox(string text, bool pressed, bool disabled = false) => new()
    {
        Text = text,
        ButtonPressed = pressed,
        Disabled = disabled,
        FocusMode = FocusModeEnum.None,
    };

    private static LineEdit MakeNumericField(string placeholder, Action onCommit)
    {
        var edit = new LineEdit
        {
            PlaceholderText = placeholder,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        edit.TextSubmitted += _ => onCommit();
        edit.FocusExited += onCommit;
        return edit;
    }

    private static LineEdit MakeLabeledNumeric(HBoxContainer parent, string label, Action onCommit)
    {
        parent.AddChild(MakeCaption(label));
        LineEdit edit = MakeNumericField("0", onCommit);
        parent.AddChild(edit);
        return edit;
    }

    // =============================================================================================
    //  Compact Reusable Sub-Widgets (SliderField, RgbColorEditor, ColorGradeEditor)
    // =============================================================================================

    private sealed class SliderField
    {
        private readonly HSlider _slider;
        private readonly Label _valueLabel;
        private readonly string _format;
        private bool _updating;

        public SliderField(
            string label,
            float min,
            float max,
            float step,
            string format,
            Action<float> onChanged,
            Action? onDragEnded = null)
        {
            _format = format;
            Row = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            Row.AddChild(MakeFixedCaption(label, 120f));

            _valueLabel = new Label
            {
                CustomMinimumSize = new Vector2(48f, 0f),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _valueLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);

            _slider = new HSlider
            {
                MinValue = min,
                MaxValue = max,
                Step = step,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                FocusMode = FocusModeEnum.None,
            };
            _slider.ValueChanged += val =>
            {
                float f = (float)val;
                _valueLabel.Text = f.ToString(_format, CultureInfo.InvariantCulture);
                if (!_updating)
                    onChanged(f);
            };
            if (onDragEnded is not null)
                _slider.DragEnded += _ => onDragEnded();
            Row.AddChild(_slider);
            Row.AddChild(_valueLabel);
        }

        public HBoxContainer Row { get; }

        public float Value => (float)_slider.Value;

        public void SetValue(float value)
        {
            _updating = true;
            try
            {
                _slider.Value = Math.Clamp(value, (float)_slider.MinValue, (float)_slider.MaxValue);
                _valueLabel.Text = value.ToString(_format, CultureInfo.InvariantCulture);
            }
            finally
            {
                _updating = false;
            }
        }
    }

    private sealed class RgbColorEditor
    {
        private readonly ColorRect _swatch;
        private readonly SliderField _r;
        private readonly SliderField _g;
        private readonly SliderField _b;
        private bool _updating;

        public RgbColorEditor(
            string title,
            float maxChannel,
            Action<NVec3, bool> onChanged,
            Action onDragEnded)
        {
            Root = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };

            var header = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            Root.AddChild(header);
            var titleLbl = MakeCaption(title);
            titleLbl.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            header.AddChild(titleLbl);

            _swatch = new ColorRect
            {
                CustomMinimumSize = new Vector2(56f, 16f),
                Color = Colors.White,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            header.AddChild(_swatch);

            void Emit()
            {
                if (_updating || _r is null || _g is null || _b is null) return;
                NVec3 rgb = new(_r.Value, _g.Value, _b.Value);
                UpdateSwatch(rgb);
                onChanged(rgb, true);
            }

            _r = new SliderField("  Red", 0f, maxChannel, 0.02f, "0.00", _ => Emit(), onDragEnded);
            _g = new SliderField("  Green", 0f, maxChannel, 0.02f, "0.00", _ => Emit(), onDragEnded);
            _b = new SliderField("  Blue", 0f, maxChannel, 0.02f, "0.00", _ => Emit(), onDragEnded);
            Root.AddChild(_r.Row);
            Root.AddChild(_g.Row);
            Root.AddChild(_b.Row);
        }

        public VBoxContainer Root { get; }

        public void SetRgb(NVec3 rgb)
        {
            _updating = true;
            try
            {
                _r.SetValue(rgb.X);
                _g.SetValue(rgb.Y);
                _b.SetValue(rgb.Z);
                UpdateSwatch(rgb);
            }
            finally
            {
                _updating = false;
            }
        }

        private void UpdateSwatch(NVec3 rgb)
        {
            _swatch.Color = new Color(
                Math.Clamp(rgb.X, 0f, 1f),
                Math.Clamp(rgb.Y, 0f, 1f),
                Math.Clamp(rgb.Z, 0f, 1f),
                1f);
        }
    }

    private sealed class ColorGradeEditor
    {
        private readonly ColorRect[] _sampleSwatches = new ColorRect[GradePreviewSamples.Length];
        private readonly ColorRect _tintSwatch;
        private readonly VBoxContainer _slidersBox;
        private readonly EditorHudButton _resetBtn;
        private readonly EditorHudButton? _toggleBtn;
        private readonly SliderField _tintR;
        private readonly SliderField _tintG;
        private readonly SliderField _tintB;
        private readonly SliderField _hue;
        private readonly SliderField _sat;
        private readonly SliderField _contrast;
        private readonly SliderField _bright;
        private bool _updating;
        private bool _expanded;

        public ColorGradeEditor(
            string title,
            float hudScale,
            Action<DecorColorGrade, bool> onChanged,
            Action onDragEnded,
            bool collapsible = false,
            bool startExpanded = true)
        {
            _expanded = !collapsible || startExpanded;

            Root = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            _slidersBox = new VBoxContainer
            {
                Visible = _expanded,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                MouseFilter = MouseFilterEnum.Ignore,
            };

            var header = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            Root.AddChild(header);

            if (collapsible)
            {
                _toggleBtn = new EditorHudButton(title, _expanded ? EditorIconId.ChevronDown : EditorIconId.ChevronRight, compact: true, scale: hudScale);
                _toggleBtn.Pressed += () =>
                {
                    _expanded = !_expanded;
                    _slidersBox.Visible = _expanded;
                    _toggleBtn.SetIcon(_expanded ? EditorIconId.ChevronDown : EditorIconId.ChevronRight);
                };
                header.AddChild(_toggleBtn);
            }
            else
            {
                var lbl = MakeCaption(title);
                lbl.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                header.AddChild(lbl);
            }

            // Live graded preview swatch strip (tint + 4 graded reference swatches)
            var swatchRow = new HBoxContainer { SizeFlagsHorizontal = collapsible ? SizeFlags.ExpandFill : SizeFlags.ShrinkEnd, MouseFilter = MouseFilterEnum.Ignore };
            swatchRow.Alignment = BoxContainer.AlignmentMode.End;
            header.AddChild(swatchRow);

            _tintSwatch = new ColorRect { CustomMinimumSize = new Vector2(18f, 16f), Color = Colors.White, MouseFilter = MouseFilterEnum.Ignore, TooltipText = "Tint RGB" };
            swatchRow.AddChild(_tintSwatch);

            for (int i = 0; i < GradePreviewSamples.Length; i++)
            {
                _sampleSwatches[i] = new ColorRect
                {
                    CustomMinimumSize = new Vector2(18f, 16f),
                    Color = ToGodotColor(GradePreviewSamples[i]),
                    MouseFilter = MouseFilterEnum.Ignore,
                    TooltipText = "Live graded sample swatch",
                };
                swatchRow.AddChild(_sampleSwatches[i]);
            }

            _resetBtn = new EditorHudButton("Reset", compact: true, scale: hudScale)
            {
                TooltipText = "Reset colour grade to neutral identity",
            };
            _resetBtn.Pressed += () =>
            {
                SetGrade(DecorColorGrade.Identity);
                onChanged(DecorColorGrade.Identity, false);
            };
            header.AddChild(_resetBtn);

            Root.AddChild(_slidersBox);

            void Emit()
            {
                if (_updating) return;
                DecorColorGrade grade = ReadGrade();
                UpdateSwatches(grade);
                onChanged(grade, true);
            }

            _tintR = new SliderField("Tint Red", 0f, 2f, 0.02f, "0.00", _ => Emit(), onDragEnded);
            _tintG = new SliderField("Tint Green", 0f, 2f, 0.02f, "0.00", _ => Emit(), onDragEnded);
            _tintB = new SliderField("Tint Blue", 0f, 2f, 0.02f, "0.00", _ => Emit(), onDragEnded);
            _hue = new SliderField("Hue Shift (°)", -180f, 180f, 1f, "+0;-0;0", _ => Emit(), onDragEnded);
            _sat = new SliderField("Saturation", 0f, 2.5f, 0.02f, "0.00", _ => Emit(), onDragEnded);
            _contrast = new SliderField("Contrast", 0.2f, 2.5f, 0.02f, "0.00", _ => Emit(), onDragEnded);
            _bright = new SliderField("Brightness", 0.2f, 2.5f, 0.02f, "0.00", _ => Emit(), onDragEnded);

            _slidersBox.AddChild(_tintR.Row);
            _slidersBox.AddChild(_tintG.Row);
            _slidersBox.AddChild(_tintB.Row);
            _slidersBox.AddChild(_hue.Row);
            _slidersBox.AddChild(_sat.Row);
            _slidersBox.AddChild(_contrast.Row);
            _slidersBox.AddChild(_bright.Row);
        }

        public VBoxContainer Root { get; }

        public void ApplyScale(float scale)
        {
            _resetBtn.HudScale = scale;
            if (_toggleBtn is not null)
                _toggleBtn.HudScale = scale;
        }

        public void SetGrade(DecorColorGrade grade)
        {
            _updating = true;
            try
            {
                _tintR.SetValue(grade.TintRgb.X);
                _tintG.SetValue(grade.TintRgb.Y);
                _tintB.SetValue(grade.TintRgb.Z);
                _hue.SetValue(DecorColorGrade.NormalizeHueShift(grade.HueShiftDeg));
                _sat.SetValue(grade.Saturation);
                _contrast.SetValue(grade.Contrast);
                _bright.SetValue(grade.Brightness);
                UpdateSwatches(grade);
            }
            finally
            {
                _updating = false;
            }
        }

        private DecorColorGrade ReadGrade() => new(
            new NVec3(_tintR.Value, _tintG.Value, _tintB.Value),
            _hue.Value,
            _sat.Value,
            _contrast.Value,
            _bright.Value);

        private void UpdateSwatches(DecorColorGrade grade)
        {
            _tintSwatch.Color = ToGodotColor(grade.TintRgb);
            for (int i = 0; i < GradePreviewSamples.Length; i++)
                _sampleSwatches[i].Color = ToGodotColor(grade.ApplyToRgb(GradePreviewSamples[i]));
        }

        private static Color ToGodotColor(NVec3 rgb) => new(
            Math.Clamp(rgb.X, 0f, 1f),
            Math.Clamp(rgb.Y, 0f, 1f),
            Math.Clamp(rgb.Z, 0f, 1f),
            1f);
    }

    private sealed class OverlayLayerCardView
    {
        private readonly EditorStyleEditorPanel _owner;
        private readonly VBoxContainer _box;
        private readonly Label _title;
        private readonly EditorHudButton _upBtn;
        private readonly EditorHudButton _downBtn;
        private readonly EditorHudButton _delBtn;
        private readonly OptionButton _channelOption;
        private readonly OptionButton _blendOption;
        private readonly LineEdit _texEdit;
        private readonly EditorHudButton _presetTexBtn;
        private readonly SliderField _strengthSlider;
        private readonly SliderField _contrastSlider;
        private readonly SliderField _scaleSlider;
        private readonly LineEdit _heightMinEdit;
        private readonly LineEdit _heightMaxEdit;
        private readonly ColorGradeEditor _gradeEditor;
        private WeatheringChannel _currentChannel = WeatheringChannel.Dirt;

        public OverlayLayerCardView(EditorStyleEditorPanel owner)
        {
            _owner = owner;
            Card = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            _box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            Card.AddChild(_box);

            var head = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            _box.AddChild(head);

            _title = MakeSectionHeader("Layer 1");
            _title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            head.AddChild(_title);

            _upBtn = new EditorHudButton("Up", compact: true, scale: owner.HudScale);
            _upBtn.Pressed += () => _owner.EditSession(s => s.MoveOverlayLayer(_owner._selectedRole, LayerIndex, LayerIndex - 1));
            head.AddChild(_upBtn);

            _downBtn = new EditorHudButton("Down", compact: true, scale: owner.HudScale);
            _downBtn.Pressed += () => _owner.EditSession(s => s.MoveOverlayLayer(_owner._selectedRole, LayerIndex, LayerIndex + 1));
            head.AddChild(_downBtn);

            _delBtn = new EditorHudButton("Remove", EditorIconId.ActionDelete, compact: true, scale: owner.HudScale);
            _delBtn.Pressed += () => _owner.EditSession(s => s.RemoveOverlayLayer(_owner._selectedRole, LayerIndex));
            head.AddChild(_delBtn);

            var chRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            _box.AddChild(chRow);
            chRow.AddChild(MakeFixedCaption("Channel", 80f));

            _channelOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
            foreach (WeatheringChannel ch in DecorThemeEditorSession.ActiveWeatheringChannels)
                _channelOption.AddItem(ch.ToString());
            _channelOption.ItemSelected += idx =>
            {
                if (!_owner._syncingUi && idx >= 0 && idx < DecorThemeEditorSession.ActiveWeatheringChannels.Count)
                    _owner.EditSession(s => s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex,
                        channel: DecorThemeEditorSession.ActiveWeatheringChannels[(int)idx]));
            };
            chRow.AddChild(_channelOption);

            chRow.AddChild(MakeFixedCaption("Blend", 48f));
            _blendOption = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, FocusMode = FocusModeEnum.None };
            foreach (VmapBlend b in DecorThemeEditorSession.AllBlendModes)
                _blendOption.AddItem(b.ToString());
            _blendOption.ItemSelected += idx =>
            {
                if (!_owner._syncingUi && idx >= 0 && idx < DecorThemeEditorSession.AllBlendModes.Count)
                    _owner.EditSession(s => s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex,
                        blendMode: DecorThemeEditorSession.AllBlendModes[(int)idx]));
            };
            chRow.AddChild(_blendOption);

            var texRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            _box.AddChild(texRow);
            texRow.AddChild(MakeFixedCaption("Texture", 80f));
            _texEdit = MakeLineEdit("textures/terrain01x/ground/mud01");
            _texEdit.TextChanged += text => _owner.EditSession(s =>
                s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex, texture: text, coalesceKey: $"layer.{LayerIndex}.tex"));
            texRow.AddChild(_texEdit);

            _presetTexBtn = new EditorHudButton("Preset", compact: true, scale: owner.HudScale)
            {
                TooltipText = "Use default shipped texture for this weathering channel",
            };
            _presetTexBtn.Pressed += () => _owner.EditSession(s =>
                s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex,
                    texture: DecorThemeEditorSession.DefaultOverlayTextureForChannel(_currentChannel)));
            texRow.AddChild(_presetTexBtn);

            _strengthSlider = new SliderField("Strength", 0f, 1f, 0.02f, "0.00",
                v => _owner.EditSession(s => s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex, strength: v, coalesceKey: $"layer.{LayerIndex}.str")),
                () => _owner.Session?.CommitCoalesceGroup());
            _box.AddChild(_strengthSlider.Row);

            _contrastSlider = new SliderField("Contrast", 0.1f, 4f, 0.05f, "0.00",
                v => _owner.EditSession(s => s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex, contrast: v, coalesceKey: $"layer.{LayerIndex}.con")),
                () => _owner.Session?.CommitCoalesceGroup());
            _box.AddChild(_contrastSlider.Row);

            _scaleSlider = new SliderField("UV Scale", 0.25f, 4f, 0.05f, "0.00",
                v => _owner.EditSession(s => s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex, scale: v, coalesceKey: $"layer.{LayerIndex}.scl")),
                () => _owner.Session?.CommitCoalesceGroup());
            _box.AddChild(_scaleSlider.Row);

            var heightRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            _box.AddChild(heightRow);
            heightRow.AddChild(MakeFixedCaption("Height Min/Max", 110f));
            _heightMinEdit = MakeNumericField("0", CommitHeights);
            _heightMaxEdit = MakeNumericField("0", CommitHeights);
            heightRow.AddChild(_heightMinEdit);
            heightRow.AddChild(_heightMaxEdit);

            _gradeEditor = new ColorGradeEditor(
                "Layer Grade",
                owner.HudScale,
                onChanged: (grade, coalesce) => _owner.EditSession(s =>
                    s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex, grade: grade, coalesceKey: coalesce ? $"layer.{LayerIndex}.grade" : null)),
                onDragEnded: () => _owner.Session?.CommitCoalesceGroup(),
                collapsible: true,
                startExpanded: false);
            _box.AddChild(_gradeEditor.Root);

            ApplyScale(owner.HudScale);
        }

        public PanelContainer Card { get; }
        public int LayerIndex { get; private set; }

        public void Sync(int layerIndex, int totalCount, DecorMaterialLayerSpec layer)
        {
            LayerIndex = layerIndex;
            _currentChannel = layer.Channel;

            _title.Text = $"Layer {layerIndex + 1} · {layer.Channel}";
            _upBtn.Visible = layerIndex > 0;
            _downBtn.Visible = layerIndex + 1 < totalCount;

            int chIdx = IndexOf(DecorThemeEditorSession.ActiveWeatheringChannels, layer.Channel);
            if (chIdx >= 0)
                _channelOption.Select(chIdx);

            int bIdx = IndexOf(DecorThemeEditorSession.AllBlendModes, layer.BlendMode);
            if (bIdx >= 0)
                _blendOption.Select(bIdx);

            SetLineEditIfUnfocused(_texEdit, layer.Texture);
            _strengthSlider.SetValue(layer.Strength);
            _contrastSlider.SetValue(layer.Contrast);
            _scaleSlider.SetValue(layer.Scale);
            SetLineEditIfUnfocused(_heightMinEdit, FormatFloat(layer.HeightMin));
            SetLineEditIfUnfocused(_heightMaxEdit, FormatFloat(layer.HeightMax));
            _gradeEditor.SetGrade(layer.Grade);
        }

        public void ApplyScale(float scale)
        {
            Card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(scale, raised: false, padH: 8f, padV: 6f));
            _box.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, scale));
            _upBtn.HudScale = scale;
            _downBtn.HudScale = scale;
            _delBtn.HudScale = scale;
            _presetTexBtn.HudScale = scale;
            _gradeEditor.ApplyScale(scale);
        }

        private void CommitHeights()
        {
            if (_owner._syncingUi) return;
            if (TryParseFloat(_heightMinEdit.Text, out float hMin) && TryParseFloat(_heightMaxEdit.Text, out float hMax))
                _owner.EditSession(s => s.UpdateOverlayLayer(_owner._selectedRole, LayerIndex, heightMin: hMin, heightMax: hMax, coalesceKey: $"layer.{LayerIndex}.h"));
        }
    }

    private sealed class KitRuleRowView
    {
        private readonly EditorStyleEditorPanel _owner;
        private readonly CheckBox _toggle;
        private readonly EditorHudButton _selectBtn;
        private readonly EditorHudButton _dupBtn;
        private readonly EditorHudButton _delBtn;

        public KitRuleRowView(EditorStyleEditorPanel owner)
        {
            _owner = owner;
            Row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };

            _toggle = new CheckBox { FocusMode = FocusModeEnum.None };
            _toggle.Toggled += on => _owner.EditSession(s => s.SetKitRuleEnabled(RuleIndex, on));
            Row.AddChild(_toggle);

            _selectBtn = new EditorHudButton(string.Empty, compact: true, scale: owner.HudScale)
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                ContentAlignment = BoxContainer.AlignmentMode.Begin,
            };
            _selectBtn.Pressed += () =>
            {
                if (_owner.Session is null) return;
                _owner._selectedRuleIndex = RuleIndex;
                _owner.RefreshAll();
            };
            Row.AddChild(_selectBtn);

            _dupBtn = new EditorHudButton(null, EditorIconId.ActionCopy, compact: true, scale: owner.HudScale)
            {
                TooltipText = "Duplicate rule",
            };
            _dupBtn.Pressed += () =>
            {
                if (_owner.Session is null) return;
                _owner._selectedRuleIndex = _owner.Session.DuplicateKitRule(RuleIndex);
            };
            Row.AddChild(_dupBtn);

            _delBtn = new EditorHudButton(null, EditorIconId.ActionDelete, compact: true, scale: owner.HudScale)
            {
                TooltipText = "Delete rule",
            };
            _delBtn.Pressed += () => _owner.EditSession(s => s.RemoveKitRule(RuleIndex));
            Row.AddChild(_delBtn);

            ApplyScale(owner.HudScale);
        }

        public HBoxContainer Row { get; }
        public int RuleIndex { get; private set; }

        public void Sync(int ruleIndex, DecorKitRule rule, bool isSelected)
        {
            RuleIndex = ruleIndex;
            bool enabled = rule.DensityWeight > 0f;
            _toggle.SetPressedNoSignal(enabled);
            _toggle.TooltipText = enabled ? "Rule enabled (click to disable)" : "Rule disabled (click to re-enable)";

            string summary = $"{rule.RuleId} · {rule.Kind}: {rule.ProfileOrModuleId} @ {rule.TargetClass}";
            _selectBtn.SetLabel(summary);
            _selectBtn.IsActive = isSelected;
            _selectBtn.TooltipText = string.IsNullOrWhiteSpace(rule.PlainReason) ? summary : rule.PlainReason;
        }

        public void ApplyScale(float scale)
        {
            Row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, scale));
            _selectBtn.HudScale = scale;
            _dupBtn.HudScale = scale;
            _delBtn.HudScale = scale;
        }
    }
}
