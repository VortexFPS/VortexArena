using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Formats.Lighting;
using VortexArena.Game.Editor.Hud;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Decor;

/// <summary>
/// The first page ("Style"): panel host for the Decorate workspace (backlog D15, overhaul plan §11.2, Mockup 7).
///
/// <para>Hosts two cleanly docked <see cref="EditorHudPanel"/> cards over the live 3D preview:</para>
/// <list type="bullet">
///   <item><b>Left — Style Gallery:</b> plain-word search, category filter chips, and scrollable theme cards
///     with live 5-swatch colour-graded palette strips (Floor / Wall / Trim / Accent / Light). Scrolling the
///     mouse wheel over a card flips through its variants without clicking.</item>
///   <item><b>Right — Active Style Inspector:</b> variant chips + prev/next buttons (scroll-wheel flips variants),
///     three deterministic seed roll presets (<c>Roll 1</c> / <c>Roll 2</c> / <c>Roll 3</c>) + <c>Shuffle (R)</c>,
///     all six live sliders (<c>Detail</c>, <c>Wear &amp; age</c>, <c>Clutter</c>, <c>Greenery</c>,
///     <c>Light warmth</c>, <c>Brightness</c>), four <c>Keep from original</c> switches (<c>Shape &amp; collision</c>
///     permanently locked ON with padlock badge), live fairness badge, and <c>"Make your own style from this one"</c>
///     opening the D21 <see cref="EditorStyleEditorPanel"/>.</item>
/// </list>
/// Zero <c>_Process</c> nodes and zero raw string-keyed Godot calls (<c>XG0001</c> clean).
/// </summary>
public sealed partial class EditorDecorStylePanel : Control
{
    public const float TopOffsetPx = 102f;
    public const float BottomMarginPx = EditorStatusBar.BaseHeight + 10f;
    public const float SideMarginPx = 10f;
    public const float GalleryWidthPx = 304f;
    public const float InspectorWidthPx = 330f;

    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    private readonly EditorHudPanel _galleryPanel;
    private readonly LineEdit _searchEdit;
    private readonly HFlowContainer _categoryFlow;
    private readonly List<Control> _categoryButtons = new();
    private readonly ScrollContainer _galleryScroll;
    private readonly VBoxContainer _galleryList;
    private readonly List<StyleCardView> _cardViews = new();
    private readonly List<DecorThemePack> _pendingCardPacks = new();
    private int _pendingCardIndex;
    private string _pendingActiveId = string.Empty;
    private string _pendingActiveVarId = string.Empty;
    private const int ImmediateGalleryCards = 6;
    private const int GalleryCardsPerFrame = 3;
    private readonly Label _galleryEmptyLabel;

    private readonly EditorHudPanel _inspectorPanel;
    private readonly ScrollContainer _inspectorScroll;
    private readonly VBoxContainer _inspectorContent;
    private readonly Label _themeDescLabel;
    private readonly PanelContainer _variantBox;
    private readonly HBoxContainer _variantHeaderRow;
    private readonly Label _variantTitleLabel;
    private readonly EditorHudButton _prevVariantBtn;
    private readonly EditorHudButton _nextVariantBtn;
    private readonly HFlowContainer _variantFlow;
    private readonly List<Control> _variantChips = new();

    private readonly Label _rollsHeader;
    private readonly HBoxContainer _rollsRow;
    private readonly EditorHudButton[] _rollPresetButtons = new EditorHudButton[3];
    private readonly EditorHudButton _shuffleBtn;
    private readonly Label _seedReadoutLabel;
    private readonly LineEdit _seedInput;
    private readonly EditorHudButton[] _generators = new EditorHudButton[2];

    private readonly Label _dialsHeader;
    private readonly DialSliderRow _detailSlider;
    private readonly DialSliderRow _wearSlider;
    private readonly DialSliderRow _clutterSlider;
    private readonly DialSliderRow _greenerySlider;
    private readonly DialSliderRow _warmthSlider;
    private readonly DialSliderRow _brightnessSlider;

    private readonly Label _districtsHeader;
    private readonly EditorHudButton[] _districtButtons = new EditorHudButton[8];
    private readonly DialSliderRow _teamSlider;
    private VmapDocument? _teamsOf;

    private readonly Label _lightingHeader;
    private readonly EditorHudButton[] _pathButtons = new EditorHudButton[3];
    private readonly EditorHudButton[] _qualityButtons = new EditorHudButton[3];
    private HFlowContainer _qualityRow = null!;
    private MapLighting? _builtLighting;
    private readonly Label _keepHeader;
    private readonly CheckBox _keepCollisionCheck;
    private readonly CheckBox _keepItemsCheck;
    private readonly CheckBox _keepTexturesCheck;
    private readonly CheckBox _keepLightsCheck;

    private readonly EditorHudChip _fairnessChip;
    private readonly EditorHudButton _makeOwnStyleBtn;
    private readonly EditorHudButton _proceedBtn;

    private readonly Dictionary<string, string> _cardPreviewVariants = new(StringComparer.OrdinalIgnoreCase);

    private VmapDocument? _document;
    private DecorThemeCatalog _catalog = DecorThemeCatalog.Empty;
    private DecorThemePack? _activeTheme;
    private DecorSolution? _solution;
    private string _searchQuery = string.Empty;
    private DecorThemeCategory? _categoryFilter;

    private float _hudScale = 1f;
    private bool _interactive = true;
    private bool _syncingUi;
    private int _builtCatalogCount = -1;
    private string _builtSearch = "\0";
    private DecorThemeCategory? _builtCategory;
    private string _builtActiveThemeId = "\0";
    private string _builtActiveVariantId = "\0";
    private uint _builtDecorVersion = uint.MaxValue;
    private string _builtSolutionFp = "\0";

    public EditorDecorStylePanel()
    {
        Name = "EditorDecorStylePanel";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // =========================================================================
        //  Left Docked Panel: Searchable Style Gallery
        // =========================================================================
        _galleryPanel = new EditorHudPanel
        {
            PanelId = "decor.style.gallery",
            Name = "StyleGalleryPanel",
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            GrowHorizontal = GrowDirection.End,
            GrowVertical = GrowDirection.Both,
        };
        _galleryPanel.ConfigureHeader("Styles", EditorIconId.WorkspaceDecorate, collapsible: true, closable: false);
        _galleryPanel.SetRaised(true);
        AddChild(_galleryPanel);

        _searchEdit = new LineEdit
        {
            Name = "StyleSearchEdit",
            PlaceholderText = "Search styles (gothic, pipes, moss…)",
            ClearButtonEnabled = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _searchEdit.TextChanged += OnSearchChanged;
        _galleryPanel.Body.AddChild(_searchEdit);

        _categoryFlow = new HFlowContainer
        {
            Name = "CategoryFlow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _galleryPanel.Body.AddChild(_categoryFlow);

        _galleryScroll = new ScrollContainer
        {
            Name = "GalleryScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _galleryPanel.Body.AddChild(_galleryScroll);

        _galleryList = new VBoxContainer
        {
            Name = "GalleryList",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _galleryScroll.AddChild(_galleryList);

        _galleryEmptyLabel = new Label
        {
            Name = "GalleryEmpty",
            Text = "No styles match your search.",
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _galleryList.AddChild(_galleryEmptyLabel);

        // =========================================================================
        //  Right Docked Panel: Active Theme, Variants, Rolls, 6 Dials & Keep Switches
        // =========================================================================
        _inspectorPanel = new EditorHudPanel
        {
            PanelId = "decor.style.inspector",
            Name = "StyleInspectorPanel",
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            GrowHorizontal = GrowDirection.Begin,
            GrowVertical = GrowDirection.Both,
        };
        _inspectorPanel.ConfigureHeader("Style Settings", EditorIconId.ActionSettings, collapsible: true, closable: false);
        _inspectorPanel.SetRaised(true);
        AddChild(_inspectorPanel);

        _inspectorScroll = new ScrollContainer
        {
            Name = "InspectorScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _inspectorPanel.Body.AddChild(_inspectorScroll);

        _inspectorContent = new VBoxContainer
        {
            Name = "InspectorContent",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _inspectorScroll.AddChild(_inspectorContent);

        _themeDescLabel = new Label
        {
            Name = "ThemeDescription",
            Text = "Pick a style on the left to dress the map live.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _inspectorContent.AddChild(_themeDescLabel);

        // ---- Variant Switcher (chips + prev/next + scroll-wheel flip) ----
        _variantBox = new VariantWheelBox(delta => StepActiveVariant(delta))
        {
            Name = "VariantSection",
        };
        _inspectorContent.AddChild(_variantBox);

        var variantCol = new VBoxContainer { Name = "VariantCol", MouseFilter = MouseFilterEnum.Ignore };
        _variantBox.AddChild(variantCol);

        _variantHeaderRow = new HBoxContainer { Name = "VariantHeaderRow", MouseFilter = MouseFilterEnum.Ignore };
        variantCol.AddChild(_variantHeaderRow);

        _variantTitleLabel = MakeSectionHeader("COLOR SCHEME (WHEEL TO FLIP)", EditorHudPalette.DimText);
        _variantTitleLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _variantHeaderRow.AddChild(_variantTitleLabel);

        _prevVariantBtn = new EditorHudButton("‹", icon: null, compact: true, scale: _hudScale)
        {
            Name = "PrevVariantButton",
            TooltipText = "Previous color scheme",
        };
        _prevVariantBtn.Pressed += () => StepActiveVariant(-1);
        _variantHeaderRow.AddChild(_prevVariantBtn);

        _nextVariantBtn = new EditorHudButton("›", icon: null, compact: true, scale: _hudScale)
        {
            Name = "NextVariantButton",
            TooltipText = "Next color scheme",
        };
        _nextVariantBtn.Pressed += () => StepActiveVariant(1);
        _variantHeaderRow.AddChild(_nextVariantBtn);

        _variantFlow = new HFlowContainer
        {
            Name = "VariantFlow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        variantCol.AddChild(_variantFlow);

        // ---- Seed Rolls (3 deterministic presets + Shuffle R) ----
        var rollsHeaderRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _inspectorContent.AddChild(rollsHeaderRow);

        _rollsHeader = MakeSectionHeader("SEED ROLL", EditorHudPalette.DimText);
        _rollsHeader.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        rollsHeaderRow.AddChild(_rollsHeader);

        _seedReadoutLabel = new Label
        {
            Name = "SeedReadout",
            Text = "Seed #1",
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        rollsHeaderRow.AddChild(_seedReadoutLabel);

        _rollsRow = new HBoxContainer { Name = "RollsRow", MouseFilter = MouseFilterEnum.Ignore };
        _inspectorContent.AddChild(_rollsRow);

        for (int i = 0; i < 3; i++)
        {
            int presetSeed = DecorWorkspaceModel.RollPresetSeeds[i];
            var rollBtn = new EditorHudButton($"Roll {i + 1}", icon: null, compact: true, scale: _hudScale)
            {
                Name = $"RollPreset{i + 1}",
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                TooltipText = $"Deterministic variation seed #{presetSeed}",
            };
            rollBtn.Pressed += () => ApplyRollSeed(presetSeed);
            _rollPresetButtons[i] = rollBtn;
            _rollsRow.AddChild(rollBtn);
        }

        _shuffleBtn = new EditorHudButton("Shuffle", icon: null, keyHint: "R", compact: true, scale: _hudScale)
        {
            Name = "ShuffleSeedButton",
            TooltipText = "Try a fresh deterministic seed roll (R)",
        };
        _shuffleBtn.Pressed += ShuffleSeed;
        _rollsRow.AddChild(_shuffleBtn);

        var generatorRow = new HBoxContainer { Name = "StyleGenerators" };
        _inspectorContent.AddChild(generatorRow);
        _seedInput = new LineEdit
        {
            PlaceholderText = "Seed",
            TooltipText = "Type a seed. Enter sets placement only. Pristine and Reclaimed generate all six dials and a color scheme from this seed. Leave blank for a fresh roll.",
            MaxLength = 11, SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _seedInput.TextSubmitted += value =>
        {
            if (int.TryParse(value, out int seed)) ApplyRollSeed(seed);
            _seedInput.ReleaseFocus();
        };
        generatorRow.AddChild(_seedInput);
        for (int i = 0; i < _generators.Length; i++)
        {
            bool aged = i == 1;
            var button = new EditorHudButton(aged ? "Reclaimed" : "Pristine", icon: null, compact: true, scale: _hudScale)
            {
                TooltipText = "Generate a color scheme and six new dial values. Keeps room edits, pins and preservation settings. Undo as one change.",
            };
            button.Pressed += () =>
            {
                if (_document is null || _activeTheme is null) return;
                int seed = Random.Shared.Next(); // capture-audit: map editor style panel randomize button
                if (_seedInput.Text.Length > 0 && !int.TryParse(_seedInput.Text, out seed))
                {
                    _seedInput.GrabFocus();
                    _seedInput.SelectAll();
                    return;
                }
                OpSubmitted?.Invoke(DecorWorkspaceModel.GenerateStyle(_document, _activeTheme, seed, aged));
            };
            _generators[i] = button;
            generatorRow.AddChild(button);
        }

        _inspectorContent.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });

        // ---- 6 Live Dials ----
        _dialsHeader = MakeSectionHeader("HOW FAR IT GOES", EditorHudPalette.DimText);
        _inspectorContent.AddChild(_dialsHeader);

        _detailSlider = new DialSliderRow("Detail", 0f, 1f, 0.02f, FormatPercent,
            v => SubmitDials(detail: v));
        _inspectorContent.AddChild(_detailSlider.Root);

        _wearSlider = new DialSliderRow("Wear & age", 0f, 1f, 0.02f, FormatPercent,
            v => SubmitDials(wear: v));
        _inspectorContent.AddChild(_wearSlider.Root);

        _clutterSlider = new DialSliderRow("Clutter", 0f, 1f, 0.02f, FormatPercent,
            v => SubmitDials(clutter: v));
        _inspectorContent.AddChild(_clutterSlider.Root);

        _greenerySlider = new DialSliderRow("Greenery", 0f, 1f, 0.02f, FormatPercent,
            v => SubmitDials(greenery: v));
        _inspectorContent.AddChild(_greenerySlider.Root);

        _warmthSlider = new DialSliderRow("Light warmth", -1f, 1f, 0.05f, FormatWarmth,
            v => SubmitDials(lightWarmth: v));
        _inspectorContent.AddChild(_warmthSlider.Root);

        _brightnessSlider = new DialSliderRow("Brightness", 0.25f, 2.0f, 0.05f, FormatMultiplier,
            v => SubmitDials(brightness: v));
        _inspectorContent.AddChild(_brightnessSlider.Root);

        _inspectorContent.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });

        // ---- Which rooms share a district ----
        _districtsHeader = MakeSectionHeader("DISTRICTS", EditorHudPalette.DimText);
        _inspectorContent.AddChild(_districtsHeader);
        var districts = new HFlowContainer { Name = "DistrictModes", MouseFilter = MouseFilterEnum.Ignore };
        _inspectorContent.AddChild(districts);
        AddDistricts(DecorDistrictMode.Auto, "Auto", "By side on a map with team bases, by area on any other.");
        AddDistricts(DecorDistrictMode.Area, "Area", "Rooms that open into each other share a district. Doors and narrow ways part them.");
        AddDistricts(DecorDistrictMode.Room, "Room", "Every room gets a district unlike the one next door.");
        AddDistricts(DecorDistrictMode.Floor, "Floor level", "By the height of the floor: cellars, main floor, upper decks.");
        AddDistricts(DecorDistrictMode.Ceiling, "Ceiling height", "By the height of the room: low passages, rooms, halls.");
        AddDistricts(DecorDistrictMode.Quadrant, "Quadrant", "By the corner of the map a room lies in.");
        AddDistricts(DecorDistrictMode.Side, "Sides", "Both bases alike, and the middle of the map apart from them.");
        AddDistricts(DecorDistrictMode.Single, "One style", "The first district of the style everywhere.");

        void AddDistricts(DecorDistrictMode mode, string label, string hint)
        {
            var button = new EditorHudButton(label, icon: null, compact: true, scale: _hudScale) { TooltipText = hint };
            button.Pressed += () =>
            {
                if (_document is null || _document.Decor.Recipe.Districts == mode) return;
                OpSubmitted?.Invoke(DecorWorkspaceModel.BuildSetDistrictsOp(_document, districts: mode));
            };
            districts.AddChild(button);
            _districtButtons[(int)mode] = button;
        }

        _teamSlider = new DialSliderRow("Team colors", 0f, 1f, 0.05f, FormatPercent, v =>
        {
            if (!_syncingUi && _document is not null)
                OpSubmitted?.Invoke(DecorWorkspaceModel.BuildSetDistrictsOp(_document, teamColours: v));
        });
        _teamSlider.Root.TooltipText = "How strongly each team's side is painted and lit in its color.";
        _inspectorContent.AddChild(_teamSlider.Root);

        _inspectorContent.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });

        _lightingHeader = MakeSectionHeader("MAP LIGHTING", EditorHudPalette.DimText);
        _inspectorContent.AddChild(_lightingHeader);
        var paths = new HFlowContainer();
        _inspectorContent.AddChild(paths);
        AddPath(LightingPath.Legacy, "Original", "Use the existing editor and map lighting settings.");
        AddPath(LightingPath.Q3Map2, "q3map2", "Show the exact offline compiler result. Save and bake with vx light after edits. Generated decoration requires Enhanced or Original.");
        AddPath(LightingPath.Enhanced, "Enhanced", "Trace contact shadows and bounced light. Use editor_lighting to set budgets.");

        _qualityRow = new HFlowContainer { Visible = false };
        _inspectorContent.AddChild(_qualityRow);
        AddQuality(0, "Fast", "Every light is baked into the map: no moving shadows from the sun or the lamps, no mirrored room. The highest frame rate.");
        AddQuality(1, "Balanced", "The sun and the two strongest lamps cast live shadows. Polished surfaces mirror the room.");
        AddQuality(2, "High", "Balanced, with wider soft shadows, traced trim, contact shading and screen-space reflections.");

        void AddQuality(int quality, string label, string hint)
        {
            var button = new EditorHudButton(label, icon: null, compact: true, scale: _hudScale) { TooltipText = hint };
            button.Pressed += () =>
            {
                if (_document?.Worldspawn() is not { } world) return;
                var current = MapLighting.Read(_document);
                if (current.Path != LightingPath.Enhanced || current.Quality == quality) return;
                // Fast owes its speed to having no live light at all. Leaving it brings the usual two back.
                int shadows = quality == 0 ? 0 : current.Quality == 0 && current.Shadows == 0 ? Math.Min(2, current.Lights) : current.Shadows;
                var value = FormattableString.Invariant(
                    $"enhanced {current.Luxel} {current.Rays} {current.Lights} {shadows} {quality}");
                OpSubmitted?.Invoke(new SetEntityKeyOp(world.Id, MapLighting.Key, value));
            };
            _qualityRow.AddChild(button);
            _qualityButtons[quality] = button;
        }

        void AddPath(LightingPath mode, string label, string hint)
        {
            var button = new EditorHudButton(label, icon: null, compact: true, scale: _hudScale) { TooltipText = hint };
            button.Pressed += () =>
            {
                if (_document?.Worldspawn() is not { } world || MapLighting.Read(_document).Path == mode) return;
                OpSubmitted?.Invoke(new SetEntityKeyOp(world.Id, MapLighting.Key, mode.ToString().ToLowerInvariant()));
            };
            paths.AddChild(button);
            _pathButtons[(int)mode] = button;
        }

        // ---- Keep from Original Map Switches ----
        _keepHeader = MakeSectionHeader("KEEP FROM ORIGINAL MAP", EditorHudPalette.DimText);
        _inspectorContent.AddChild(_keepHeader);

        _keepCollisionCheck = new CheckBox
        {
            Name = "KeepCollisionCheck",
            Text = "🔒 Shape & collision (locked)",
            ButtonPressed = true,
            Disabled = true,
            FocusMode = FocusModeEnum.None,
            TooltipText = "Fairness rule: decoration is render-only and never changes walkable collision.",
        };
        _inspectorContent.AddChild(_keepCollisionCheck);

        _keepItemsCheck = new CheckBox
        {
            Name = "KeepItemsCheck",
            Text = "Items & jump pads",
            ButtonPressed = true,
            FocusMode = FocusModeEnum.None,
            TooltipText = "Keep spawns, weapons, pickups, flags, and jump pads visually clear and unchanged.",
        };
        _keepItemsCheck.Toggled += on => SubmitKeepSwitches(keepItems: on);
        _inspectorContent.AddChild(_keepItemsCheck);

        _keepTexturesCheck = new CheckBox
        {
            Name = "KeepTexturesCheck",
            Text = "My textures",
            ButtonPressed = false,
            FocusMode = FocusModeEnum.None,
            TooltipText = "Keep the map's existing brush textures and add trims/props around them.",
        };
        _keepTexturesCheck.Toggled += on => SubmitKeepSwitches(keepCustomTextures: on);
        _inspectorContent.AddChild(_keepTexturesCheck);

        _keepLightsCheck = new CheckBox
        {
            Name = "KeepLightsCheck",
            Text = "My lights",
            ButtonPressed = false,
            FocusMode = FocusModeEnum.None,
            TooltipText = "Preserve the map's own light entities instead of replacing room lighting.",
        };
        _keepLightsCheck.Toggled += on => SubmitKeepSwitches(keepCustomLights: on);
        _inspectorContent.AddChild(_keepLightsCheck);

        // ---- Fairness Badge & Footer Actions ----
        _fairnessChip = new EditorHudChip("Fair · 0 issues", EditorTone.Good, EditorIconId.StatusOk, filled: false, scale: _hudScale)
        {
            Name = "FairnessBadge",
            Flat = true,
            TooltipText = "Automated D14 fairness guarantee: identical collision, clear doorways, protected gameplay pieces.",
        };
        _inspectorPanel.Body.AddChild(_fairnessChip);

        _makeOwnStyleBtn = new EditorHudButton("Make your own style from this one", EditorIconId.ModeCreate, compact: true, scale: _hudScale)
        {
            Name = "MakeOwnStyleButton",
            Role = EditorButtonRole.Ghost,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Clone the active style into the D21 Style Editor to customize colours, layers, and kit rules",
        };
        _makeOwnStyleBtn.Pressed += () => OpenStyleEditorRequested?.Invoke(_activeTheme);
        _inspectorPanel.Body.AddChild(_makeOwnStyleBtn);

        _proceedBtn = new EditorHudButton("Edit the result ›", icon: null, compact: false, scale: _hudScale)
        {
            Name = "ProceedToRefineButton",
            Role = EditorButtonRole.Primary,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Move, add or remove single pieces with the mouse. Clicking a decoration in the view does the same.",
        };
        _proceedBtn.Pressed += () => ProceedToRefineRequested?.Invoke();
        _inspectorPanel.Body.AddChild(_proceedBtn);

        ApplyHudScale(1f);
    }

    // =============================================================================================
    //  Public Events & Properties
    // =============================================================================================

    public event Action<IVmapOp>? OpSubmitted;
    public event Action<DecorThemePack?>? OpenStyleEditorRequested;
    public event Action? ProceedToRefineRequested;

    public bool HasTextInputFocus => (GodotObject.IsInstanceValid(_searchEdit) && _searchEdit.HasFocus())
        || (GodotObject.IsInstanceValid(_seedInput) && _seedInput.HasFocus());

    public bool ContainsPoint(Vector2 screenPos)
        => Visible && (_galleryPanel.ContainsPoint(screenPos) || _inspectorPanel.ContainsPoint(screenPos));

    public void SetInteractive(bool interactive)
    {
        _interactive = interactive;
        _galleryPanel.SetInteractive(interactive);
        _inspectorPanel.SetInteractive(interactive);
    }

    public void ApplyHudScale(float scale)
    {
        _hudScale = EditorHudStyle.ClampScale(scale);
        _galleryPanel.ApplyHudScale(_hudScale);
        _inspectorPanel.ApplyHudScale(_hudScale);
        ApplyChrome();
    }

    public void RefreshChrome()
    {
        _galleryPanel.RefreshChrome();
        _inspectorPanel.RefreshChrome();
        ApplyChrome();
    }

    /// <summary>Change-gated sync from <see cref="EditorDecorateWorkspace"/>.</summary>
    public void Sync(
        VmapDocument? doc,
        DecorThemeCatalog catalog,
        DecorThemePack? activeTheme,
        DecorSolution? solution,
        bool visible, bool generating = false, bool failed = false)
    {
        if (Visible != visible)
            Visible = visible;

        if (!visible)
            return;

        _document = doc;
        _catalog = catalog ?? DecorThemeCatalog.Empty;
        _activeTheme = activeTheme;
        _solution = solution;

        uint decorVer = doc?.Decor.DecorVersion ?? 0u;
        string activeThemeId = doc?.Decor.Recipe.ThemeId ?? string.Empty;
        string activeVariantId = doc?.Decor.Recipe.VariantId ?? string.Empty;
        string solFp = generating ? "generating" : failed ? "failed" : solution?.SolutionFingerprint ?? string.Empty;

        bool catalogChanged = _catalog.Packs.Count != _builtCatalogCount;
        bool galleryListChanged = catalogChanged
            || !string.Equals(_searchQuery, _builtSearch, StringComparison.Ordinal)
            || _categoryFilter != _builtCategory;
        bool selectionChanged = !string.Equals(activeThemeId, _builtActiveThemeId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(activeVariantId, _builtActiveVariantId, StringComparison.OrdinalIgnoreCase);

        // A theme that brings its own lights also changes the path nobody chose.
        var settings = MapLighting.Read(doc);
        if (settings != _builtLighting || catalogChanged)
        {
            _builtLighting = settings;
            int mode = (int)settings.Path;
            _qualityRow.Visible = settings.Path == LightingPath.Enhanced;
            for (int i = 0; i < _qualityButtons.Length; i++) _qualityButtons[i].IsActive = i == settings.Quality;
            for (int i = 0; i < _pathButtons.Length; i++) _pathButtons[i].IsActive = i == mode;
        }

        bool inspectorChanged = catalogChanged
            || decorVer != _builtDecorVersion
            || selectionChanged
            || !string.Equals(solFp, _builtSolutionFp, StringComparison.Ordinal);

        if (catalogChanged)
            RebuildCategoryChips();

        if (galleryListChanged)
            RebuildGalleryCards();
        else if (selectionChanged)
            UpdateGalleryCardSelection(activeThemeId, activeVariantId);

        if (_pendingCardIndex < _pendingCardPacks.Count)
            PumpPendingGalleryCards(GalleryCardsPerFrame);

        if (inspectorChanged)
        {
            RefreshInspector();
            if (generating || failed)
            {
                _fairnessChip.SetText(failed ? "Preview failed" : "Generating preview…");
                _fairnessChip.SetTone(failed ? EditorTone.Bad : EditorTone.Info, filled: true);
                _fairnessChip.SetIcon(failed ? EditorIconId.StatusWarning : EditorIconId.WorkspaceDecorate);
            }
        }

        _builtCatalogCount = _catalog.Packs.Count;
        _builtSearch = _searchQuery;
        _builtCategory = _categoryFilter;
        _builtActiveThemeId = activeThemeId;
        _builtActiveVariantId = activeVariantId;
        _builtDecorVersion = decorVer;
        _builtSolutionFp = solFp;

        if (galleryListChanged || inspectorChanged)
            SetInteractive(_interactive);
    }

    /// <summary>Advance to a new deterministic seed roll (wired to <c>R</c> / <c>Shuffle</c>).</summary>
    public void ShuffleSeed()
    {
        if (_document is null)
            return;
        int nextSeed = DecorWorkspaceModel.ComputeNextRollSeed(_document.Decor.Recipe.Seed);
        ApplyRollSeed(nextSeed);
    }

    // =============================================================================================
    //  UI Actions -> Atomic SetDecorStateOp
    // =============================================================================================

    private void OnSearchChanged(string text)
    {
        _searchQuery = text ?? string.Empty;
        RebuildGalleryCards();
        _builtSearch = _searchQuery;
        SetInteractive(_interactive);
    }

    private void SelectTheme(DecorThemePack pack, string? explicitVariantId = null)
    {
        if (_document is null)
            return;

        string? varId = explicitVariantId;
        if (string.IsNullOrWhiteSpace(varId) && _cardPreviewVariants.TryGetValue(pack.Id, out string? previewVar))
            varId = previewVar;

        SetDecorStateOp op = DecorWorkspaceModel.BuildSelectThemeOp(_document, pack.Id, varId, pack);
        OpSubmitted?.Invoke(op);
    }

    private void SelectVariant(string variantId)
    {
        if (_document is null || _activeTheme is null)
            return;

        _cardPreviewVariants[_activeTheme.Id] = variantId;
        SetDecorStateOp op = DecorWorkspaceModel.BuildSetVariantOp(_document, variantId);
        OpSubmitted?.Invoke(op);
    }

    private void StepActiveVariant(int delta)
    {
        if (_document is null || _activeTheme is null)
            return;

        DecorVariantSpec? next = DecorWorkspaceModel.StepVariant(_activeTheme, _document.Decor.Recipe.VariantId, delta);
        if (next is not null)
            SelectVariant(next.Id);
    }

    private void OnCardWheelFlip(DecorThemePack pack, int delta)
    {
        string currentVar = _cardPreviewVariants.TryGetValue(pack.Id, out string? saved)
            ? saved
            : (_document is not null && string.Equals(_document.Decor.Recipe.ThemeId, pack.Id, StringComparison.OrdinalIgnoreCase)
                ? _document.Decor.Recipe.VariantId
                : pack.DefaultVariant?.Id ?? string.Empty);

        DecorVariantSpec? next = DecorWorkspaceModel.StepVariant(pack, currentVar, delta);
        if (next is null)
            return;

        _cardPreviewVariants[pack.Id] = next.Id;
        if (_document is not null && string.Equals(_document.Decor.Recipe.ThemeId, pack.Id, StringComparison.OrdinalIgnoreCase))
        {
            SelectVariant(next.Id);
        }
        else
        {
            UpdateGalleryCardSelection(_document?.Decor.Recipe.ThemeId ?? string.Empty,
                _document?.Decor.Recipe.VariantId ?? string.Empty);
        }
    }

    private void ApplyRollSeed(int seed)
    {
        if (_document is null)
            return;
        OpSubmitted?.Invoke(DecorWorkspaceModel.BuildRollSeedOp(_document, seed));
    }

    private void SubmitDials(
        float? detail = null,
        float? wear = null,
        float? clutter = null,
        float? greenery = null,
        float? lightWarmth = null,
        float? brightness = null)
    {
        if (_syncingUi || _document is null)
            return;

        SetDecorStateOp op = DecorWorkspaceModel.BuildSetDialsOp(
            _document,
            detail: detail,
            wear: wear,
            clutter: clutter,
            greenery: greenery,
            lightWarmth: lightWarmth,
            brightness: brightness);
        OpSubmitted?.Invoke(op);
    }

    private void SubmitKeepSwitches(
        bool? keepItems = null,
        bool? keepCustomTextures = null,
        bool? keepCustomLights = null)
    {
        if (_syncingUi || _document is null)
            return;

        SetDecorStateOp op = DecorWorkspaceModel.BuildSetKeepSwitchesOp(
            _document,
            keepItems: keepItems,
            keepCustomTextures: keepCustomTextures,
            keepCustomLights: keepCustomLights);
        OpSubmitted?.Invoke(op);
    }

    // =============================================================================================
    //  Dynamic Rebuilders
    // =============================================================================================

    private void RebuildCategoryChips()
    {
        ClearNodes(_categoryFlow, _categoryButtons);
        IReadOnlyList<DecorThemeCategory> cats = DecorWorkspaceModel.GetCategoriesInCatalog(_catalog);

        var allBtn = new EditorHudButton("All", icon: null, compact: true, scale: _hudScale)
        {
            IsActive = !_categoryFilter.HasValue,
            TooltipText = "Show all theme categories",
        };
        allBtn.Pressed += () =>
        {
            _categoryFilter = null;
            RebuildCategoryChips();
            RebuildGalleryCards();
            _builtCategory = null;
            SetInteractive(_interactive);
        };
        _categoryFlow.AddChild(allBtn);
        _categoryButtons.Add(allBtn);

        for (int i = 0; i < cats.Count; i++)
        {
            DecorThemeCategory cat = cats[i];
            var btn = new EditorHudButton(cat.ToString(), icon: null, compact: true, scale: _hudScale)
            {
                IsActive = _categoryFilter == cat,
                TooltipText = $"Filter gallery to {cat} styles",
            };
            btn.Pressed += () =>
            {
                _categoryFilter = _categoryFilter == cat ? null : cat;
                RebuildCategoryChips();
                RebuildGalleryCards();
                _builtCategory = _categoryFilter;
                SetInteractive(_interactive);
            };
            _categoryFlow.AddChild(btn);
            _categoryButtons.Add(btn);
        }
    }

    private void RebuildGalleryCards()
    {
        for (int i = 0; i < _cardViews.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_cardViews[i]))
            {
                _galleryList.RemoveChild(_cardViews[i]);
                _cardViews[i].QueueFree();
            }
        }
        _cardViews.Clear();
        _pendingCardPacks.Clear();
        _pendingCardIndex = 0;

        IReadOnlyList<DecorThemePack> filtered = DecorWorkspaceModel.FilterThemes(_catalog, _searchQuery, _categoryFilter);
        _galleryPanel.SetHeaderTitle(string.Create(CultureInfo.InvariantCulture, $"Styles ({filtered.Count})"));
        _galleryEmptyLabel.Visible = filtered.Count == 0;

        _pendingActiveId = _document?.Decor.Recipe.ThemeId ?? string.Empty;
        _pendingActiveVarId = _document?.Decor.Recipe.VariantId ?? string.Empty;

        for (int i = 0; i < filtered.Count; i++)
            _pendingCardPacks.Add(filtered[i]);

        // Populate the first screenful immediately so the scroll viewport looks complete on frame 0, then
        // stream remaining below-the-fold cards 3/frame to eliminate the 60-170 ms TextServer shaping spike.
        PumpPendingGalleryCards(ImmediateGalleryCards);
    }

    private void PumpPendingGalleryCards(int maxCount)
    {
        if (_pendingCardIndex >= _pendingCardPacks.Count)
            return;

        int end = Math.Min(_pendingCardPacks.Count, _pendingCardIndex + maxCount);
        for (int i = _pendingCardIndex; i < end; i++)
        {
            DecorThemePack pack = _pendingCardPacks[i];
            bool isSelected = string.Equals(pack.Id, _pendingActiveId, StringComparison.OrdinalIgnoreCase);

            string previewVarId = isSelected && !string.IsNullOrWhiteSpace(_pendingActiveVarId)
                ? _pendingActiveVarId
                : (_cardPreviewVariants.TryGetValue(pack.Id, out string? saved)
                    ? saved
                    : pack.DefaultVariant?.Id ?? string.Empty);

            DecorVariantSpec? previewVar = pack.FindVariant(previewVarId) ?? pack.DefaultVariant;
            var card = new StyleCardView(
                pack,
                previewVar,
                isSelected,
                _hudScale,
                onClick: selectedVarId => SelectTheme(pack, selectedVarId),
                onWheel: delta => OnCardWheelFlip(pack, delta));
            _galleryList.AddChild(card);
            _cardViews.Add(card);
        }
        _pendingCardIndex = end;
        if (_pendingCardIndex >= _pendingCardPacks.Count)
            SetInteractive(_interactive);
    }

    private void UpdateGalleryCardSelection(string activeId, string activeVarId)
    {
        _pendingActiveId = activeId;
        _pendingActiveVarId = activeVarId;
        for (int i = 0; i < _cardViews.Count; i++)
        {
            StyleCardView card = _cardViews[i];
            if (!GodotObject.IsInstanceValid(card))
                continue;
            DecorThemePack pack = card.Pack;
            bool isSelected = string.Equals(pack.Id, activeId, StringComparison.OrdinalIgnoreCase);
            string previewVarId = isSelected && !string.IsNullOrWhiteSpace(activeVarId)
                ? activeVarId
                : (_cardPreviewVariants.TryGetValue(pack.Id, out string? saved)
                    ? saved
                    : pack.DefaultVariant?.Id ?? string.Empty);
            DecorVariantSpec? previewVar = pack.FindVariant(previewVarId) ?? pack.DefaultVariant;
            card.UpdateState(isSelected, previewVar);
        }
    }

    private void RefreshInspector()
    {
        _syncingUi = true;
        try
        {
            DecorRecipeState? recipe = _document?.Decor.Recipe;
            bool hasTheme = _activeTheme is not null;

            _inspectorPanel.SetHeaderTitle(hasTheme ? _activeTheme!.DisplayName : "No Style Selected");
            _themeDescLabel.Text = hasTheme
                ? (string.IsNullOrWhiteSpace(_activeTheme!.Description)
                    ? $"{_activeTheme.Category} procedural decoration style."
                    : _activeTheme.Description)
                : "Select a style card on the left to decorate the map in real time.";

            RebuildVariantChips();

            int seed = recipe?.Seed ?? DecorRecipeState.DefaultSeed;
            _seedReadoutLabel.Text = string.Create(CultureInfo.InvariantCulture, $"Seed #{seed}");
            for (int i = 0; i < _rollPresetButtons.Length; i++)
                _rollPresetButtons[i].IsActive = seed == DecorWorkspaceModel.RollPresetSeeds[i];

            _detailSlider.SetValue(recipe?.Detail ?? DecorRecipeState.DefaultDetail);
            _wearSlider.SetValue(recipe?.Wear ?? DecorRecipeState.DefaultWear);
            _clutterSlider.SetValue(recipe?.Clutter ?? DecorRecipeState.DefaultClutter);
            _greenerySlider.SetValue(recipe?.Greenery ?? DecorRecipeState.DefaultGreenery);
            _warmthSlider.SetValue(recipe?.LightWarmth ?? DecorRecipeState.DefaultLightWarmth);
            _brightnessSlider.SetValue(recipe?.Brightness ?? DecorRecipeState.DefaultBrightness);

            var mode = recipe?.Districts ?? DecorDistrictMode.Auto;
            for (int i = 0; i < _districtButtons.Length; i++) _districtButtons[i].IsActive = i == (int)mode;
            _teamSlider.SetValue(recipe?.TeamColours ?? DecorRecipeState.DefaultTeamColours);
            if (!ReferenceEquals(_teamsOf, _document))
            {
                _teamsOf = _document;
                _teamSlider.Root.Visible = _document is not null && DecorTeams.Find(_document).Count > 0;
            }

            DecorGameplayKeepDefaults keep = DecorWorkspaceModel.GetEffectiveKeepSwitches(_document);
            _keepCollisionCheck.SetPressedNoSignal(keep.EffectiveKeepCollision);
            _keepCollisionCheck.Disabled = true;
            _keepItemsCheck.SetPressedNoSignal(keep.KeepItems);
            _keepTexturesCheck.SetPressedNoSignal(keep.KeepCustomTextures);
            _keepLightsCheck.SetPressedNoSignal(keep.KeepCustomLights);

            DecorFairnessReport fairness = _solution?.Fairness ?? DecorFairnessReport.Clean();
            _fairnessChip.SetText(fairness.SummaryBadge);
            _fairnessChip.SetTone(fairness.Passed ? EditorTone.Good : EditorTone.Warn, filled: true);
            _fairnessChip.SetIcon(fairness.Passed ? EditorIconId.StatusOk : EditorIconId.StatusWarning);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void RebuildVariantChips()
    {
        ClearNodes(_variantFlow, _variantChips);

        if (_activeTheme is null || _activeTheme.Variants.Count == 0)
        {
            _prevVariantBtn.Disabled = true;
            _nextVariantBtn.Disabled = true;
            var noneLbl = new Label { Text = "Default", MouseFilter = MouseFilterEnum.Ignore };
            noneLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale));
            noneLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            _variantFlow.AddChild(noneLbl);
            _variantChips.Add(noneLbl);
            return;
        }

        bool canStep = _activeTheme.Variants.Count > 1;
        _prevVariantBtn.Disabled = !canStep;
        _nextVariantBtn.Disabled = !canStep;

        string currentVarId = _document?.Decor.Recipe.VariantId ?? string.Empty;
        DecorVariantSpec? resolved = _activeTheme.FindVariant(currentVarId) ?? _activeTheme.DefaultVariant;

        for (int i = 0; i < _activeTheme.Variants.Count; i++)
        {
            DecorVariantSpec v = _activeTheme.Variants[i];
            bool active = resolved is not null && string.Equals(v.Id, resolved.Id, StringComparison.OrdinalIgnoreCase);
            var btn = new EditorHudButton(v.DisplayName, icon: null, compact: true, scale: _hudScale)
            {
                IsActive = active,
                TooltipText = $"Paint the map in the '{v.DisplayName}' colors.",
            };
            btn.SetLeading(MakeSwatches(DecorWorkspaceModel.GetPaletteSwatches(_activeTheme, v), _hudScale));
            btn.Pressed += () => SelectVariant(v.Id);
            _variantFlow.AddChild(btn);
            _variantChips.Add(btn);
        }
    }

    /// <summary>The wall, frame, accent and light of a color scheme side by side, small enough for a chip.</summary>
    private static HBoxContainer MakeSwatches(DecorThemePaletteSwatches colors, float scale)
    {
        var strip = new HBoxContainer
        {
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(28, scale), EditorHudStyle.Px(10, scale)),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        strip.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        AddSwatch(strip, colors.Wall);
        AddSwatch(strip, colors.Trim);
        AddSwatch(strip, colors.Accent);
        AddSwatch(strip, colors.Light);
        return strip;
    }

    private static Color ToSwatchColor(NVec3 rgb)
        => new(Math.Clamp(rgb.X, 0f, 1f), Math.Clamp(rgb.Y, 0f, 1f), Math.Clamp(rgb.Z, 0f, 1f), 1f);

    private static ColorRect AddSwatch(HBoxContainer strip, NVec3 rgb)
    {
        var rect = new ColorRect
        {
            Color = ToSwatchColor(rgb),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        strip.AddChild(rect);
        return rect;
    }

    private void ApplyChrome()
    {
        float s = _hudScale;
        float top = EditorHudStyle.Px(TopOffsetPx, s);
        float bottom = EditorHudStyle.Px(BottomMarginPx, s);
        float margin = EditorHudStyle.Px(SideMarginPx, s);
        float gw = EditorHudStyle.Px(GalleryWidthPx, s);
        float iw = EditorHudStyle.Px(InspectorWidthPx, s);

        _galleryPanel.OffsetLeft = margin;
        _galleryPanel.OffsetRight = margin + gw;
        _galleryPanel.OffsetTop = top;
        _galleryPanel.OffsetBottom = -bottom;
        _galleryPanel.CustomMinimumSize = new Vector2(gw, 0f);

        _inspectorPanel.OffsetRight = -margin;
        _inspectorPanel.OffsetLeft = -(margin + iw);
        _inspectorPanel.OffsetTop = top;
        _inspectorPanel.OffsetBottom = -bottom;
        _inspectorPanel.CustomMinimumSize = new Vector2(iw, 0f);

        int sep = EditorHudStyle.Px(5, s);
        _categoryFlow.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(4, s));
        _categoryFlow.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, s));
        _galleryList.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _inspectorContent.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _variantHeaderRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _variantFlow.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(4, s));
        _variantFlow.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, s));
        _rollsRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));

        _variantBox.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: true, padH: 7f, padV: 5f));

        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        _themeDescLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _themeDescLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _galleryEmptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _galleryEmptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _seedReadoutLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
        _seedReadoutLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Accent);

        ApplySectionFont(_variantTitleLabel, s);
        ApplySectionFont(_rollsHeader, s);
        ApplySectionFont(_dialsHeader, s);
        ApplySectionFont(_lightingHeader, s);
        ApplySectionFont(_districtsHeader, s);
        foreach (var button in _districtButtons) button.HudScale = s;
        foreach (var button in _pathButtons) button.HudScale = s;
        foreach (var button in _qualityButtons) button.HudScale = s;
        ApplySectionFont(_keepHeader, s);

        _prevVariantBtn.HudScale = s;
        _nextVariantBtn.HudScale = s;
        for (int i = 0; i < _rollPresetButtons.Length; i++)
            _rollPresetButtons[i].HudScale = s;
        _shuffleBtn.HudScale = s;
        foreach (var button in _generators) button.HudScale = s;
        _fairnessChip.HudScale = s;
        _makeOwnStyleBtn.HudScale = s;
        _proceedBtn.HudScale = s;

        _detailSlider.ApplyScale(s);
        _wearSlider.ApplyScale(s);
        _clutterSlider.ApplyScale(s);
        _greenerySlider.ApplyScale(s);
        _warmthSlider.ApplyScale(s);
        _brightnessSlider.ApplyScale(s);
        _teamSlider.ApplyScale(s);
        foreach (var check in new[] { _keepCollisionCheck, _keepItemsCheck, _keepTexturesCheck, _keepLightsCheck })
            check.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);

        for (int i = 0; i < _cardViews.Count; i++)
            _cardViews[i].ApplyScale(s);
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

    private static void ClearNodes(Node parent, List<Control> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (GodotObject.IsInstanceValid(list[i]))
            {
                if (list[i].GetParent() == parent)
                    parent.RemoveChild(list[i]);
                list[i].QueueFree();
            }
        }
        list.Clear();
    }

    private static string FormatPercent(float v) => string.Create(CultureInfo.InvariantCulture, $"{MathF.Round(v * 100f):0}%");
    private static string FormatWarmth(float v) => string.Create(CultureInfo.InvariantCulture, $"{(v >= 0f ? "+" : "")}{MathF.Round(v * 100f):0}");
    private static string FormatMultiplier(float v) => string.Create(CultureInfo.InvariantCulture, $"{v:0.00}×");

    // =============================================================================================
    //  Nested Helper Controls (Zero _Process, Zero XG0001)
    // =============================================================================================

    private sealed partial class VariantWheelBox : PanelContainer
    {
        private readonly Action<int> _onWheel;

        public VariantWheelBox(Action<int> onWheel)
        {
            _onWheel = onWheel;
            MouseFilter = MouseFilterEnum.Stop;
        }

        public override void _GuiInput(InputEvent @event)
        {
            if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelUp })
            {
                AcceptEvent();
                _onWheel(-1);
            }
            else if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelDown })
            {
                AcceptEvent();
                _onWheel(1);
            }
        }
    }

    private sealed partial class StyleCardView : PanelContainer
    {
        private readonly Action<string?> _onClick;
        private readonly Action<int> _onWheel;
        private readonly VBoxContainer _col;
        private readonly HBoxContainer _swatchStrip;
        private readonly ColorRect[] _swatches = new ColorRect[5];
        private readonly Label _titleLabel;
        private readonly Label _badgeLabel;
        private readonly Label _descLabel;
        private DecorVariantSpec? _previewVariant;
        private bool _selected;
        private bool _hovered;
        private float _scale;

        public DecorThemePack Pack { get; }

        public StyleCardView(
            DecorThemePack pack,
            DecorVariantSpec? previewVariant,
            bool selected,
            float scale,
            Action<string?> onClick,
            Action<int> onWheel)
        {
            Pack = pack;
            _previewVariant = previewVariant;
            _selected = selected;
            _scale = scale;
            _onClick = onClick;
            _onWheel = onWheel;

            SizeFlagsHorizontal = SizeFlags.ExpandFill;
            MouseFilter = MouseFilterEnum.Stop;
            MouseDefaultCursorShape = CursorShape.PointingHand;

            string varLabel = previewVariant?.DisplayName ?? "Default";
            TooltipText = $"{pack.DisplayName} ({pack.Category}) — Color scheme: {varLabel}\nScroll wheel over card to preview color schemes; click to apply.";

            _col = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            AddChild(_col);

            // 5-swatch colour-graded palette bar (Floor | Wall | Trim | Accent | Light)
            _swatchStrip = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            _swatchStrip.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 1);
            _col.AddChild(_swatchStrip);

            DecorThemePaletteSwatches sw = DecorWorkspaceModel.GetPaletteSwatches(pack, previewVariant);
            _swatches[0] = AddSwatch(_swatchStrip, sw.Floor);
            _swatches[1] = AddSwatch(_swatchStrip, sw.Wall);
            _swatches[2] = AddSwatch(_swatchStrip, sw.Trim);
            _swatches[3] = AddSwatch(_swatchStrip, sw.Accent);
            _swatches[4] = AddSwatch(_swatchStrip, sw.Light);

            var titleRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            _col.AddChild(titleRow);

            _titleLabel = new Label
            {
                Text = pack.DisplayName,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            titleRow.AddChild(_titleLabel);

            _badgeLabel = new Label
            {
                Text = $"{pack.Category} · {varLabel}",
                HorizontalAlignment = HorizontalAlignment.Right,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, // the style's name is never the one that gives way
                MouseFilter = MouseFilterEnum.Ignore,
            };
            titleRow.AddChild(_badgeLabel);

            _descLabel = new Label
            {
                Text = string.IsNullOrWhiteSpace(pack.Description)
                    ? $"{pack.Variants.Count} color schemes · {pack.KitRules.Count} kit rules"
                    : pack.Description,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MaxLinesVisible = 2,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _col.AddChild(_descLabel);

            MouseEntered += () => { _hovered = true; ApplyVisuals(); };
            MouseExited += () => { _hovered = false; ApplyVisuals(); };
            ApplyScale(scale);
        }

        public void UpdateState(bool selected, DecorVariantSpec? previewVariant)
        {
            bool variantChanged = !string.Equals(_previewVariant?.Id, previewVariant?.Id, StringComparison.OrdinalIgnoreCase);
            bool selectionChanged = _selected != selected;
            if (!variantChanged && !selectionChanged)
                return;

            _selected = selected;
            _previewVariant = previewVariant;

            if (variantChanged)
            {
                string varLabel = previewVariant?.DisplayName ?? "Default";
                TooltipText = $"{Pack.DisplayName} ({Pack.Category}) — Variant: {varLabel}\nScroll wheel over card to preview variants; click to apply.";
                _badgeLabel.Text = $"{Pack.Category} · {varLabel}";
                DecorThemePaletteSwatches sw = DecorWorkspaceModel.GetPaletteSwatches(Pack, previewVariant);
                _swatches[0].Color = ToSwatchColor(sw.Floor);
                _swatches[1].Color = ToSwatchColor(sw.Wall);
                _swatches[2].Color = ToSwatchColor(sw.Trim);
                _swatches[3].Color = ToSwatchColor(sw.Accent);
                _swatches[4].Color = ToSwatchColor(sw.Light);
            }

            if (selectionChanged)
                ApplyVisuals();
        }

        public override void _GuiInput(InputEvent @event)
        {
            if (@event is InputEventMouseButton { Pressed: true } mb)
            {
                if (mb.ButtonIndex == MouseButton.Left)
                {
                    AcceptEvent();
                    _onClick(_previewVariant?.Id);
                }
                else if (mb.ButtonIndex == MouseButton.WheelUp)
                {
                    AcceptEvent();
                    _onWheel(-1);
                }
                else if (mb.ButtonIndex == MouseButton.WheelDown)
                {
                    AcceptEvent();
                    _onWheel(1);
                }
            }
        }

        public void ApplyScale(float scale)
        {
            _scale = scale;
            ApplyVisuals();
        }

        private static readonly Dictionary<int, (StyleBoxFlat Normal, StyleBoxFlat Hovered, StyleBoxFlat Selected)> s_cardBoxes = new();

        private static StyleBoxFlat GetCardBox(float scale, bool selected, bool hovered)
        {
            int key = (int)MathF.Round(scale * 100f);
            if (!s_cardBoxes.TryGetValue(key, out var set))
            {
                StyleBoxFlat normal = EditorHudStyle.MakePanelBox(scale, raised: false, padH: 7f, padV: 5f);
                StyleBoxFlat hov = EditorHudStyle.MakePanelBox(scale, raised: true, padH: 7f, padV: 5f);
                hov.BorderColor = EditorHudPalette.BorderBright;
                StyleBoxFlat sel = EditorHudStyle.MakePanelBox(scale, raised: true, padH: 7f, padV: 5f);
                sel.BorderColor = EditorHudPalette.Accent;
                sel.BorderWidthLeft = EditorHudStyle.Px(3, scale);
                sel.BgColor = EditorHudPalette.SurfaceRaised.Lerp(EditorHudPalette.Accent, 0.14f);
                set = (normal, hov, sel);
                s_cardBoxes[key] = set;
            }
            return selected ? set.Selected : hovered ? set.Hovered : set.Normal;
        }

        private void ApplyVisuals()
        {
            AddThemeStyleboxOverride(EditorHudStyle.PropPanel, GetCardBox(_scale, _selected, _hovered));

            _col.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, _scale));
            _swatchStrip.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(16, _scale));

            _titleLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, _scale));
            _titleLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, _selected ? EditorHudPalette.Bright : EditorHudPalette.Text);
            if (_selected && EditorHudStyle.BoldFont is { } bold)
                _titleLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
            else
                _titleLabel.RemoveThemeFontOverride(EditorHudStyle.PropFont);

            _badgeLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, _scale));
            _badgeLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, _selected ? EditorHudPalette.Accent : EditorHudPalette.DimText);

            _descLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, _scale));
            _descLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
        }
    }

    private sealed class DialSliderRow
    {
        private readonly Label _label;
        private readonly Label _valueLabel;
        private readonly HSlider _slider;
        private readonly Func<float, string> _formatter;
        private readonly Action<float> _onChanged;
        private bool _suppress;

        public DialSliderRow(
            string title,
            float min,
            float max,
            float step,
            Func<float, string> formatter,
            Action<float> onChanged)
        {
            _formatter = formatter;
            _onChanged = onChanged;

            // Single-line horizontal slider matching .slider { grid-template-columns: 96px 1fr 38px } in mock.css.
            Root = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };

            _label = new Label
            {
                Text = title,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            Root.AddChild(_label);

            _valueLabel = new Label
            {
                Text = formatter(min),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };

            _slider = new HSlider
            {
                MinValue = min,
                MaxValue = max,
                Step = step,
                Value = min,
                FocusMode = FocusModeEnum.None,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };
            // Keep the readout live but do a single solve and undo entry for a drag.
            bool dragging = false;
            _slider.DragStarted += () => dragging = true;
            _slider.DragEnded += changed =>
            {
                dragging = false;
                if (changed && !_suppress) _onChanged((float)_slider.Value);
            };
            _slider.ValueChanged += val =>
            {
                float fv = (float)val;
                _valueLabel.Text = _formatter(fv);
                if (!_suppress && !dragging)
                    _onChanged(fv);
            };
            Root.AddChild(_slider);
            Root.AddChild(_valueLabel);
        }

        public HBoxContainer Root { get; }

        public void SetValue(float value)
        {
            _suppress = true;
            _slider.Value = Math.Clamp(value, (float)_slider.MinValue, (float)_slider.MaxValue);
            _valueLabel.Text = _formatter((float)_slider.Value);
            _suppress = false;
        }

        public void ApplyScale(float scale)
        {
            Root.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, scale));
            int px = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, scale);
            int valPx = EditorHudStyle.Px(11.5f, scale);
            _label.CustomMinimumSize = new Vector2(EditorHudStyle.Px(90, scale), 0f);
            _label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _label.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
            _valueLabel.CustomMinimumSize = new Vector2(EditorHudStyle.Px(40, scale), 0f);
            _valueLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, valPx);
            _valueLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            if (EditorHudStyle.MonoFont is { } mono)
                _valueLabel.AddThemeFontOverride(EditorHudStyle.PropFont, mono);
        }
    }
}
