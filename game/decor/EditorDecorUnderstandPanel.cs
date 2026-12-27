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
/// Right-docked HUD panel "Fix detection" of the Decorate workspace. Only for a map that was read wrong: nothing here has to be confirmed
/// (overhaul plan §11.1, Mockup 8).
///
/// <para>Built on <see cref="EditorHudPanel"/> and <see cref="EditorHudStyle"/> with zero <c>_Process</c>
/// overhead and zero raw string-keyed Godot calls. Displays:</para>
/// <list type="bullet">
///   <item>Map-reading readiness summary, Re-read Map button, and colour-blind palette toggle.</item>
///   <item>Cutaway ceiling height toggle &amp; slider driving <see cref="EditorDecorShader.ApplyDiagnosticOverlay"/>
///         and <see cref="EditorDecorUnderstandOverlay"/>.</item>
///   <item>Semantic colour legend chips (<c>Floor</c>, <c>Wall</c>, <c>Ceiling</c>, <c>Pillar</c>,
///         <c>Stairs</c>, <c>Ramp</c>, <c>Doorway</c>, <c>Window</c>) with live counts.</item>
///   <item>Editable Rooms list (inline Name <see cref="LineEdit"/>, <see cref="RoomRole"/> dropdown,
///         click-to-fly camera focus, and surface/feature/entity counts).</item>
///   <item>Open <see cref="MapInterpretationQuestion"/> cards with <c>"Show me"</c> camera fly-to and
///         one-click answer buttons committing single undoable <see cref="SetDecorCorrectionOp"/> ops.</item>
///   <item><c>"This is a…"</c> quick correction bar to reclassify or ignore any surface/feature clicked in 3D.</item>
/// </list>
/// </summary>
public sealed partial class EditorDecorUnderstandPanel : EditorHudPanel
{
    public const float BaseWidthPx = 376f;
    public const float BaseScrollHeightPx = 340f;
    public const float RightMarginPx = 10f;
    public const float TopOffsetPx = 56f;

    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    private readonly bool _initialized;
    private readonly List<Control> _roomNodes = new();
    private readonly List<Control> _questionNodes = new();
    private readonly List<Control> _legendNodes = new();
    private readonly List<Control> _quickChoiceNodes = new();
    private readonly List<LineEdit> _roomNameInputs = new();

    // Top summary + toolbar
    private readonly Label _summaryLabel;
    private readonly HBoxContainer _toolbarRow;
    private readonly EditorHudButton _rereadBtn;
    private readonly EditorHudButton _colorblindBtn;

    // Cutaway ceiling height controls
    private readonly PanelContainer _cutawayBox;
    private readonly VBoxContainer _cutawayCol;
    private readonly HBoxContainer _cutawayTopRow;
    private readonly CheckButton _cutawayToggle;
    private readonly Label _cutawayValueLabel;
    private readonly HSlider _cutawaySlider;

    // Colour legend section
    private readonly Label _legendHeader;
    private readonly HFlowContainer _legendFlow;

    // Scrollable Rooms + Questions content
    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _scrollContent;
    private readonly Label _roomsHeader;
    private readonly VBoxContainer _roomsList;
    private readonly Label _roomsEmptyLabel;
    private readonly HSeparator _questionsSeparator;
    private readonly Label _questionsHeader;
    private readonly VBoxContainer _questionsList;
    private readonly Label _questionsEmptyLabel;

    // "This is a…" quick correction bar
    private readonly PanelContainer _quickBarBox;
    private readonly VBoxContainer _quickBarCol;
    private readonly HBoxContainer _quickBarHeaderRow;
    private readonly Label _quickBarTitle;
    private readonly EditorHudButton _quickBarClearBtn;
    private readonly Label _quickBarHintLabel;
    private readonly HFlowContainer _quickChoicesFlow;

    // Footer: back to the page this one was opened from
    private readonly EditorHudButton _proceedBtn;

    private VmapDocument? _document;
    private InterpretedMap? _cachedMapRef;
    private string _cachedMapFingerprint = string.Empty;
    private UnderstandViewSnapshot _snapshot = DecorUnderstandModel.BuildSnapshot(null);

    private string _builtFingerprint = string.Empty;
    private uint _builtDecorVersion = uint.MaxValue;
    private bool _builtColorblind;
    private string _builtHighlightKey = string.Empty;
    private bool _hasBuiltOnce;

    private bool _cutawayEnabled = true;
    private float _cutawayZ = 192f;
    private bool _userAdjustedCutaway;
    private bool _colorblind;
    private string? _highlightedTargetKey;
    private QuickCorrectionTarget? _selectedTarget;
    private bool _suppressUiSignals;

    public EditorDecorUnderstandPanel()
    {
        PanelId = "decor.understand";
        Name = "EditorDecorUnderstandPanel";
        Visible = false;

        AnchorLeft = 1f;
        AnchorRight = 1f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        GrowHorizontal = GrowDirection.Begin;
        GrowVertical = GrowDirection.End;

        ConfigureHeader("Understand the map", EditorIconId.WorkspaceDecorate, collapsible: true, closable: false);
        SetRaised(true);

        // ---- 1. Readiness summary & Re-read Map toolbar ----
        _summaryLabel = new Label
        {
            Name = "SummaryLabel",
            Text = _snapshot.Summary.ReadinessMessage,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_summaryLabel);

        _toolbarRow = new HBoxContainer
        {
            Name = "ToolbarRow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_toolbarRow);

        _rereadBtn = new EditorHudButton("Re-read Map", EditorIconId.ActionSearch, compact: true, scale: HudScale)
        {
            Name = "RereadMapButton",
            TooltipText = "Re-run architectural map interpretation from current brushes and blocks",
        };
        _rereadBtn.Pressed += () => RereadRequested?.Invoke();
        _toolbarRow.AddChild(_rereadBtn);

        var toolbarSpacer = new Control
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _toolbarRow.AddChild(toolbarSpacer);

        _colorblindBtn = new EditorHudButton("Alt colours", icon: null, compact: true, scale: HudScale)
        {
            Name = "ColorblindButton",
            TooltipText = "Toggle colour-blind-friendly high-contrast semantic palette",
            IsActive = _colorblind,
        };
        _colorblindBtn.Pressed += OnColorblindToggled;
        _toolbarRow.AddChild(_colorblindBtn);

        // ---- 2. Cutaway ceiling height toggle + slider ----
        _cutawayBox = new PanelContainer
        {
            Name = "CutawaySection",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_cutawayBox);

        _cutawayCol = new VBoxContainer { Name = "CutawayCol", MouseFilter = MouseFilterEnum.Ignore };
        _cutawayBox.AddChild(_cutawayCol);

        _cutawayTopRow = new HBoxContainer { Name = "CutawayTopRow", MouseFilter = MouseFilterEnum.Ignore };
        _cutawayCol.AddChild(_cutawayTopRow);

        _cutawayToggle = new CheckButton
        {
            Name = "CutawayToggle",
            Text = "Cutaway ceiling height",
            ButtonPressed = _cutawayEnabled,
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Slice ceilings and upper walls horizontally to peek into multi-story rooms",
        };
        _cutawayToggle.Toggled += OnCutawayToggled;
        _cutawayTopRow.AddChild(_cutawayToggle);

        _cutawayValueLabel = new Label
        {
            Name = "CutawayValue",
            Text = "192 u",
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _cutawayTopRow.AddChild(_cutawayValueLabel);

        _cutawaySlider = new HSlider
        {
            Name = "CutawaySlider",
            MinValue = 0,
            MaxValue = 256,
            Step = 4,
            Value = _cutawayZ,
            Editable = _cutawayEnabled,
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Drag to raise or lower the horizontal cutaway slice plane (Quake Z units)",
        };
        _cutawaySlider.ValueChanged += OnCutawaySliderChanged;
        _cutawayCol.AddChild(_cutawaySlider);

        // ---- 3. Semantic Colour Legend ----
        _legendHeader = MakeSectionHeader("WHAT I SEE IN THIS MAP", EditorHudPalette.DimText);
        Body.AddChild(_legendHeader);

        _legendFlow = new HFlowContainer
        {
            Name = "LegendFlow",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_legendFlow);

        // ---- 4. Scrollable Rooms List & Questions Section ----
        _scroll = new ScrollContainer
        {
            Name = "UnderstandScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        Body.AddChild(_scroll);

        _scrollContent = new VBoxContainer
        {
            Name = "ScrollContent",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _scroll.AddChild(_scrollContent);

        _roomsHeader = MakeSectionHeader("ROOMS (0)", EditorHudPalette.Bright);
        _scrollContent.AddChild(_roomsHeader);

        _roomsList = new VBoxContainer
        {
            Name = "RoomsList",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _scrollContent.AddChild(_roomsList);

        _roomsEmptyLabel = new Label
        {
            Name = "RoomsEmpty",
            Text = "No playable rooms detected yet.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _roomsList.AddChild(_roomsEmptyLabel);

        _questionsSeparator = new HSeparator { Name = "QuestionsSeparator", MouseFilter = MouseFilterEnum.Ignore };
        _scrollContent.AddChild(_questionsSeparator);

        _questionsHeader = MakeSectionHeader("QUESTIONS (0)", EditorHudPalette.Warn);
        _scrollContent.AddChild(_questionsHeader);

        _questionsList = new VBoxContainer
        {
            Name = "QuestionsList",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _scrollContent.AddChild(_questionsList);

        _questionsEmptyLabel = new Label
        {
            Name = "QuestionsEmpty",
            Text = "No open questions — map reading looks confident.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _questionsList.AddChild(_questionsEmptyLabel);

        // ---- 5. "This is a…" Quick Correction Bar ----
        _quickBarBox = new PanelContainer
        {
            Name = "QuickCorrectionBar",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.AddChild(_quickBarBox);

        _quickBarCol = new VBoxContainer { Name = "QuickCorrectionCol", MouseFilter = MouseFilterEnum.Ignore };
        _quickBarBox.AddChild(_quickBarCol);

        _quickBarHeaderRow = new HBoxContainer { Name = "QuickBarHeader", MouseFilter = MouseFilterEnum.Ignore };
        _quickBarCol.AddChild(_quickBarHeaderRow);

        _quickBarTitle = MakeSectionHeader("THIS IS A…", EditorHudPalette.Accent);
        _quickBarTitle.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _quickBarHeaderRow.AddChild(_quickBarTitle);

        _quickBarClearBtn = new EditorHudButton("Clear", icon: null, compact: true, scale: HudScale)
        {
            Name = "QuickBarClear",
            Visible = false,
            TooltipText = "Deselect quick correction target",
        };
        _quickBarClearBtn.Pressed += () => SetSelectedTarget(null);
        _quickBarHeaderRow.AddChild(_quickBarClearBtn);

        _quickBarHintLabel = new Label
        {
            Name = "QuickBarHint",
            Text = "Click a surface or feature in 3D to reclassify it in one click.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _quickBarCol.AddChild(_quickBarHintLabel);

        _quickChoicesFlow = new HFlowContainer
        {
            Name = "QuickChoicesFlow",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _quickBarCol.AddChild(_quickChoicesFlow);

        // ---- 6. Step progression CTA (matching Mockup 8) ----
        _proceedBtn = new EditorHudButton("‹ Done, back to decorating", icon: null, compact: false, scale: HudScale)
        {
            Name = "ProceedToStyleButton",
            Role = EditorButtonRole.Primary,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Advance to Step 2 — Choose a style",
        };
        _proceedBtn.Pressed += () => ProceedToStyleRequested?.Invoke();
        Body.AddChild(_proceedBtn);

        _initialized = true;
        ApplyPanelChrome();
        RebuildLegend();
        RebuildQuickCorrectionBar();
    }

    // =============================================================================================
    //  Public Properties, Callbacks & Events (clean Wave 6 integration surface)
    // =============================================================================================

    /// <summary>Sink wired by the workspace to apply single undoable <see cref="SetDecorCorrectionOp"/> ops.</summary>
    public Func<IVmapOp, bool>? ApplyOpSink { get; set; }

    /// <summary>Camera fly-to sink <c>(focusTargetPos, lookAtWorldPos)</c> in Quake Z-up space.</summary>
    public Action<NVec3, NVec3>? FlyToCallback { get; set; }

    /// <summary>
    /// Optional provider returning active <see cref="EditorDecorShader"/> materials so the cutaway height
    /// toggle &amp; slider automatically call <see cref="EditorDecorShader.ApplyDiagnosticOverlay"/> on them.
    /// </summary>
    public Func<IEnumerable<ShaderMaterial>>? DecorMaterialsProvider { get; set; }

    /// <summary>Raised whenever a <see cref="SetDecorCorrectionOp"/> has been applied.</summary>
    public event Action<SetDecorCorrectionOp>? CorrectionCommitted;

    /// <summary>Raised when the user clicks a room's fly button or a question's "Show me" button.</summary>
    public event Action<NVec3, NVec3>? FlyToRequested;

    /// <summary>Raised when the user clicks "Re-read Map".</summary>
    public event Action? RereadRequested;

    /// <summary>Raised whenever cutaway toggle or height slider changes: <c>(cutawayEnabled, cutawayZ)</c>.</summary>
    public event Action<bool, float>? CutawayChanged;

    /// <summary>Raised when the user toggles the colour-blind-friendly semantic palette.</summary>
    public event Action<bool>? ColorblindChanged;

    /// <summary>Raised when a room, question, or 3D target becomes highlighted (or null when cleared).</summary>
    public event Action<string?>? HighlightChanged;

    /// <summary>Raised when the user is done here.</summary>
    public event Action? ProceedToStyleRequested;

    /// <summary>True when horizontal cutaway ceiling slicing is currently enabled.</summary>
    public bool CutawayEnabled => _cutawayEnabled;

    /// <summary>Current cutaway ceiling height in Quake Z units (= Godot world Y in <see cref="EditorDecorShader"/>).</summary>
    public float CutawayZ => _cutawayZ;

    /// <summary>Effective cutaway value to pass to <see cref="EditorDecorUnderstandOverlay.Sync"/> (<c>+Inf</c> when disabled).</summary>
    public float EffectiveOverlayCutawayZ => _cutawayEnabled ? _cutawayZ : float.PositiveInfinity;

    /// <summary>True when the colour-blind-friendly semantic palette is active.</summary>
    public bool ColorblindPalette => _colorblind;

    /// <summary>Currently highlighted target key (room, feature, surface, or question), if any.</summary>
    public string? HighlightedTargetKey => _highlightedTargetKey;

    /// <summary>Currently selected surface/feature target in the <c>"This is a…"</c> quick correction bar.</summary>
    public QuickCorrectionTarget? SelectedTarget => _selectedTarget;

    /// <summary>Latest immutable view-model snapshot reflected by this panel.</summary>
    public UnderstandViewSnapshot Snapshot => _snapshot;

    /// <summary>True when any inline room-name <see cref="LineEdit"/> inside this panel holds keyboard focus.</summary>
    public bool HasTextInputFocus
    {
        get
        {
            for (int i = 0; i < _roomNameInputs.Count; i++)
            {
                LineEdit edit = _roomNameInputs[i];
                if (GodotObject.IsInstanceValid(edit) && edit.HasFocus())
                    return true;
            }
            return false;
        }
    }

    // =============================================================================================
    //  Sync & External Control API
    // =============================================================================================

    /// <summary>
    /// Synchronise panel contents with <paramref name="doc"/> and <paramref name="map"/>, rebuilding dynamic
    /// rows only when the map fingerprint, document decoration version, palette mode, or highlight changes.
    /// </summary>
    public void Sync(
        VmapDocument? doc,
        InterpretedMap? map,
        bool visible = true,
        bool? colorblind = null)
    {
        if (Visible != visible)
            Visible = visible;

        if (!visible)
            return;

        _document = doc;
        if (colorblind.HasValue && _colorblind != colorblind.Value)
        {
            _colorblind = colorblind.Value;
            _colorblindBtn.IsActive = _colorblind;
        }

        string fp = ResolveFingerprint(map);
        uint decorVer = doc?.Decor.DecorVersion ?? 0u;
        string hl = _highlightedTargetKey ?? string.Empty;

        bool changed = !_hasBuiltOnce
            || !string.Equals(fp, _builtFingerprint, StringComparison.Ordinal)
            || decorVer != _builtDecorVersion
            || _colorblind != _builtColorblind
            || !string.Equals(hl, _builtHighlightKey, StringComparison.Ordinal);

        if (!changed)
            return;

        bool mapChanged = !string.Equals(fp, _builtFingerprint, StringComparison.Ordinal);
        _snapshot = DecorUnderstandModel.BuildSnapshot(map, doc, _colorblind);

        // Keep selected quick-correction target refreshed if the map re-interpreted.
        if (_selectedTarget is not null && map is not null)
            _selectedTarget = DecorUnderstandModel.FindTargetByKey(map, _selectedTarget.TargetKey);
        else if (map is null)
            _selectedTarget = null;

        SyncCutawayRange(mapChanged);
        UpdateSummaryHeader();
        RebuildLegend();
        RebuildRoomRows();
        RebuildQuestionCards();
        RebuildQuickCorrectionBar();

        _hasBuiltOnce = true;
        _builtFingerprint = fp;
        _builtDecorVersion = decorVer;
        _builtColorblind = _colorblind;
        _builtHighlightKey = hl;

        SyncInteractivity();
    }

    /// <summary>Programmatically configure cutaway state and optionally push updates to shader materials &amp; listeners.</summary>
    public void SetCutaway(bool enabled, float cutawayZ, bool notify = true)
    {
        _cutawayEnabled = enabled;
        if (float.IsFinite(cutawayZ))
        {
            _cutawayZ = cutawayZ;
            _userAdjustedCutaway = true;
        }

        _suppressUiSignals = true;
        _cutawayToggle.ButtonPressed = _cutawayEnabled;
        _cutawaySlider.Editable = _cutawayEnabled;
        if (float.IsFinite(_cutawayZ))
        {
            if (_cutawayZ < _cutawaySlider.MinValue) _cutawaySlider.MinValue = MathF.Floor(_cutawayZ);
            if (_cutawayZ > _cutawaySlider.MaxValue) _cutawaySlider.MaxValue = MathF.Ceiling(_cutawayZ);
            _cutawaySlider.Value = _cutawayZ;
        }
        _suppressUiSignals = false;

        UpdateCutawayReadout();
        PushCutawayToProvidedMaterials();
        if (notify)
            CutawayChanged?.Invoke(_cutawayEnabled, _cutawayZ);
    }

    /// <summary>Select a 3D surface or feature in the <c>"This is a…"</c> quick correction bar.</summary>
    public void SetSelectedTarget(QuickCorrectionTarget? target)
    {
        _selectedTarget = target;
        SetHighlight(target?.TargetKey);
        RebuildQuickCorrectionBar();
        SyncInteractivity();
    }

    /// <summary>Resolve <paramref name="targetKey"/> in the current map and load it into the quick correction bar.</summary>
    public void SetSelectedTargetByKey(string? targetKey)
        => SetSelectedTarget(DecorUnderstandModel.FindTargetByKey(_cachedMapRef, targetKey));

    /// <summary>Resolve a 3D click point (Quake space) to the nearest surface/feature for quick correction.</summary>
    public void SetSelectedTargetAt(NVec3 worldPos, float maxDistance = 64f)
        => SetSelectedTarget(DecorUnderstandModel.FindTargetAt(_cachedMapRef, worldPos, maxDistance));

    /// <summary>Resolve a clicked brush id to its owning feature/surface for quick correction.</summary>
    public void SetSelectedTargetByBrushId(int brushId)
        => SetSelectedTarget(DecorUnderstandModel.FindTargetByBrushId(_cachedMapRef, brushId));

    /// <summary>
    /// Apply the panel's current cutaway ceiling height (and optional diagnostic tint) directly onto an
    /// <see cref="EditorDecorShader"/> material via <see cref="EditorDecorShader.ApplyDiagnosticOverlay"/>.
    /// Note: Quake <c>Z</c> equals Godot world <c>Y</c> under <see cref="Coords.ToGodot"/>.
    /// </summary>
    public void ApplyCutawayToMaterial(
        ShaderMaterial material,
        Color? classTint = null,
        EditorDecorOverlayMode overlayMode = EditorDecorOverlayMode.ClassTint)
    {
        ArgumentNullException.ThrowIfNull(material);
        Color tint = classTint ?? new Color(0.75f, 0.80f, 0.88f, 0.0f);
        float yMax = _cutawayEnabled ? _cutawayZ : 1e9f;
        EditorDecorShader.ApplyDiagnosticOverlay(material, overlayMode, tint, _cutawayEnabled, yMax);
    }

    /// <summary>Apply current cutaway slicing across a collection of <see cref="EditorDecorShader"/> materials.</summary>
    public void ApplyCutawayToMaterials(
        IEnumerable<ShaderMaterial> materials,
        EditorDecorOverlayMode overlayMode = EditorDecorOverlayMode.None)
    {
        ArgumentNullException.ThrowIfNull(materials);
        Color neutralTint = new(1f, 1f, 1f, 0f);
        float yMax = _cutawayEnabled ? _cutawayZ : 1e9f;
        foreach (ShaderMaterial mat in materials)
        {
            if (mat is not null && GodotObject.IsInstanceValid(mat))
                EditorDecorShader.ApplyDiagnosticOverlay(mat, overlayMode, neutralTint, _cutawayEnabled, yMax);
        }
    }

    // =============================================================================================
    //  UI Event Handlers
    // =============================================================================================

    private void OnColorblindToggled()
    {
        _colorblind = !_colorblind;
        _colorblindBtn.IsActive = _colorblind;
        _snapshot = DecorUnderstandModel.BuildSnapshot(_cachedMapRef, _document, _colorblind);
        _builtColorblind = _colorblind;
        RebuildLegend();
        RebuildRoomRows();
        RebuildQuickCorrectionBar();
        SyncInteractivity();
        ColorblindChanged?.Invoke(_colorblind);
    }

    private void OnCutawayToggled(bool pressed)
    {
        if (_suppressUiSignals)
            return;
        _cutawayEnabled = pressed;
        _cutawaySlider.Editable = pressed;
        UpdateCutawayReadout();
        PushCutawayToProvidedMaterials();
        CutawayChanged?.Invoke(_cutawayEnabled, _cutawayZ);
    }

    private void OnCutawaySliderChanged(double value)
    {
        if (_suppressUiSignals)
            return;
        _cutawayZ = (float)value;
        _userAdjustedCutaway = true;
        UpdateCutawayReadout();
        PushCutawayToProvidedMaterials();
        CutawayChanged?.Invoke(_cutawayEnabled, _cutawayZ);
    }

    private void PushCutawayToProvidedMaterials()
    {
        if (DecorMaterialsProvider is null)
            return;
        IEnumerable<ShaderMaterial>? mats = DecorMaterialsProvider();
        if (mats is not null)
            ApplyCutawayToMaterials(mats, EditorDecorOverlayMode.None);
    }

    private bool CommitOp(SetDecorCorrectionOp op)
    {
        bool applied = false;
        if (ApplyOpSink is not null)
            applied = ApplyOpSink(op);
        else if (_document is not null)
            applied = op.Apply(_document);

        if (applied)
            CorrectionCommitted?.Invoke(op);
        return applied;
    }

    private void EmitFlyTo(NVec3 focusTargetPos, NVec3 lookAtWorldPos)
    {
        FlyToCallback?.Invoke(focusTargetPos, lookAtWorldPos);
        FlyToRequested?.Invoke(focusTargetPos, lookAtWorldPos);
    }

    private void SetHighlight(string? targetKey)
    {
        string? normalized = string.IsNullOrWhiteSpace(targetKey) ? null : targetKey.Trim();
        if (string.Equals(_highlightedTargetKey, normalized, StringComparison.OrdinalIgnoreCase))
            return;
        _highlightedTargetKey = normalized;
        HighlightChanged?.Invoke(_highlightedTargetKey);
    }

    // =============================================================================================
    //  Dynamic Section Rebuilders
    // =============================================================================================

    private void SyncCutawayRange(bool mapChanged)
    {
        float minZ = _snapshot.MinZ;
        float maxZ = MathF.Max(_snapshot.MaxZ + 16f, minZ + 32f);

        if (mapChanged || !_userAdjustedCutaway)
        {
            _cutawayZ = _snapshot.DefaultCutawayZ;
            _userAdjustedCutaway = false;
        }
        else
        {
            _cutawayZ = Math.Clamp(_cutawayZ, minZ, maxZ);
        }

        _suppressUiSignals = true;
        _cutawaySlider.MinValue = minZ;
        _cutawaySlider.MaxValue = maxZ;
        _cutawaySlider.Value = _cutawayZ;
        _cutawayToggle.ButtonPressed = _cutawayEnabled;
        _cutawaySlider.Editable = _cutawayEnabled;
        _suppressUiSignals = false;

        UpdateCutawayReadout();
        if (mapChanged)
        {
            PushCutawayToProvidedMaterials();
            CutawayChanged?.Invoke(_cutawayEnabled, _cutawayZ);
        }
    }

    private void UpdateCutawayReadout()
    {
        _cutawayValueLabel.Text = _cutawayEnabled
            ? string.Create(CultureInfo.InvariantCulture, $"{_cutawayZ:0} u")
            : "Off";
        _cutawayValueLabel.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            _cutawayEnabled ? EditorHudPalette.Accent : EditorHudPalette.FaintText);
    }

    private void UpdateSummaryHeader()
    {
        UnderstandSummaryStats s = _snapshot.Summary;
        _summaryLabel.Text = s.ReadinessMessage;

        Color summaryColor = s.TotalRooms == 0 && s.TotalSurfaces == 0
            ? EditorHudPalette.DimText
            : s.UnresolvedQuestionCount > 0
                ? EditorHudPalette.Warn
                : EditorHudPalette.Good;
        _summaryLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, summaryColor);

        SetHeaderTitle(s.TotalRooms > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Understand — {s.TotalRooms} {(s.TotalRooms == 1 ? "room" : "rooms")}")
            : "Understand the map");
    }

    private void RebuildLegend()
    {
        ClearNodeList(_legendFlow, _legendNodes);
        IReadOnlyList<UnderstandClassColor> entries = _snapshot.PrimaryLegend;
        UnderstandSummaryStats stats = _snapshot.Summary;
        float scale = HudScale;

        for (int i = 0; i < entries.Count; i++)
        {
            UnderstandClassColor entry = entries[i];
            int count = entry.IsSurfaceClass && entry.SurfaceClass.HasValue
                ? stats.GetSurfaceCount(entry.SurfaceClass.Value)
                : entry.FeatureKind.HasValue
                    ? stats.GetFeatureCount(entry.FeatureKind.Value)
                    : 0;

            Color swatchCol = ToGodotColor(entry.Color);

            var chip = new PanelContainer
            {
                MouseFilter = MouseFilterEnum.Stop,
                TooltipText = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{entry.Label} ({count}) — {entry.Description}\nCue: {entry.PatternHint} ({entry.Color.ToHex()})"),
            };
            chip.AddThemeStyleboxOverride(
                EditorHudStyle.PropPanel,
                EditorHudStyle.MakeChipBox(swatchCol, scale, filled: count > 0, hovered: false));

            var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, scale));
            chip.AddChild(row);

            int swPx = EditorHudStyle.Px(9, scale);
            var swatch = new ColorRect
            {
                Color = swatchCol,
                CustomMinimumSize = new Vector2(swPx, swPx),
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            row.AddChild(swatch);

            var lbl = new Label
            {
                Text = count > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"{entry.Label} {count}")
                    : entry.Label,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, scale));
            lbl.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                count > 0 ? EditorHudPalette.Bright : EditorHudPalette.DimText);
            row.AddChild(lbl);

            _legendFlow.AddChild(chip);
            _legendNodes.Add(chip);
        }
    }

    private void RebuildRoomRows()
    {
        ClearNodeList(_roomsList, _roomNodes);
        _roomNameInputs.Clear();

        IReadOnlyList<UnderstandRoomRow> rooms = _snapshot.Rooms;
        _roomsHeader.Text = string.Create(CultureInfo.InvariantCulture, $"ROOMS ({rooms.Count})");
        _roomsEmptyLabel.Visible = rooms.Count == 0;

        float scale = HudScale;
        for (int i = 0; i < rooms.Count; i++)
        {
            Control card = BuildRoomCard(rooms[i], scale);
            _roomsList.AddChild(card);
            _roomNodes.Add(card);
        }
    }

    private Control BuildRoomCard(UnderstandRoomRow row, float scale)
    {
        bool isHighlighted = !string.IsNullOrEmpty(_highlightedTargetKey)
            && string.Equals(_highlightedTargetKey, row.RoomKey, StringComparison.OrdinalIgnoreCase);

        Color roomTint = ToGodotColor(DecorUnderstandModel.GetRoomTintColor(row.RoomId, _colorblind));
        var card = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };

        StyleBoxFlat box = EditorHudStyle.MakePanelBox(scale, raised: true, padH: 7f, padV: 6f);
        box.BorderColor = isHighlighted ? roomTint : EditorHudPalette.Border;
        box.BorderWidthLeft = EditorHudStyle.Px(3, scale);
        if (!isHighlighted)
            box.BorderColor = EditorHudPalette.WithAlpha(roomTint, 0.72f);
        card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, box);

        var col = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        col.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, scale));
        card.AddChild(col);

        // Top row: inline editable Name + Role dropdown + Fly-to button.
        var topRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        topRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, scale));
        col.AddChild(topRow);

        var nameEdit = new LineEdit
        {
            Name = string.Create(CultureInfo.InvariantCulture, $"RoomName_{row.RoomId}"),
            Text = row.DisplayName,
            PlaceholderText = string.Create(CultureInfo.InvariantCulture, $"Room {row.RoomId}"),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SelectAllOnFocus = true,
            TooltipText = "Rename this room (press Enter or click away to commit an undoable op)",
        };
        nameEdit.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, scale));

        int capturedRoomId = row.RoomId;
        string committedName = row.DisplayName;
        void CommitRename(string rawText)
        {
            if (_suppressUiSignals)
                return;
            string trimmed = rawText?.Trim() ?? string.Empty;
            if (string.Equals(trimmed, committedName, StringComparison.Ordinal))
                return;
            SetDecorCorrectionOp op = DecorUnderstandModel.BuildRenameRoomOp(_document, capturedRoomId, trimmed);
            if (CommitOp(op))
                committedName = trimmed;
        }

        nameEdit.TextSubmitted += text =>
        {
            CommitRename(text);
            nameEdit.ReleaseFocus();
        };
        nameEdit.FocusExited += () => CommitRename(nameEdit.Text);
        nameEdit.GuiInput += ev =>
        {
            if (ev is InputEventKey { Pressed: true, Keycode: Key.Escape })
            {
                nameEdit.Text = committedName;
                nameEdit.ReleaseFocus();
                nameEdit.AcceptEvent();
            }
        };
        _roomNameInputs.Add(nameEdit);
        topRow.AddChild(nameEdit);

        var roleDrop = new OptionButton
        {
            Name = string.Create(CultureInfo.InvariantCulture, $"RoomRole_{row.RoomId}"),
            FocusMode = FocusModeEnum.None,
            TooltipText = "Assign the architectural role for this room (drives style dressing)",
        };
        roleDrop.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, scale));

        IReadOnlyList<RoomRole> allRoles = DecorUnderstandModel.AllRoomRoles;
        int selectedIdx = 0;
        for (int r = 0; r < allRoles.Count; r++)
        {
            roleDrop.AddItem(DecorUnderstandModel.RoomRoleLabel(allRoles[r]), r);
            if (allRoles[r] == row.Role)
                selectedIdx = r;
        }
        roleDrop.Selected = selectedIdx;
        roleDrop.ItemSelected += idx =>
        {
            if (_suppressUiSignals)
                return;
            if (idx >= 0 && idx < allRoles.Count)
            {
                RoomRole chosen = allRoles[(int)idx];
                SetDecorCorrectionOp op = DecorUnderstandModel.BuildSetRoomRoleOp(_document, capturedRoomId, chosen);
                CommitOp(op);
            }
        };
        topRow.AddChild(roleDrop);

        var flyBtn = new EditorHudButton("Fly", icon: null, compact: true, scale: scale)
        {
            Name = string.Create(CultureInfo.InvariantCulture, $"RoomFly_{row.RoomId}"),
            TooltipText = string.Create(
                CultureInfo.InvariantCulture,
                $"Fly camera to {row.DisplayName} ({row.BoundsCenter.X:0}, {row.BoundsCenter.Y:0}, {row.BoundsCenter.Z:0})"),
        };
        flyBtn.Pressed += () =>
        {
            SetHighlight(row.RoomKey);
            EmitFlyTo(row.FocusTargetPos, row.BoundsCenter);
        };
        topRow.AddChild(flyBtn);

        // Bottom row: dimensions & counts + optional "Custom" badge.
        var metaRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        metaRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, scale));
        col.AddChild(metaRow);

        var detailLbl = new Label
        {
            Text = row.SummaryDetail,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        detailLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, scale));
        detailLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        metaRow.AddChild(detailLbl);

        if (row.HasCustomNameOrRole)
        {
            var customBadge = new EditorHudChip("Custom", EditorTone.Accent, icon: null, onClick: null, filled: false, scale: scale);
            metaRow.AddChild(customBadge);
        }

        return card;
    }

    private void RebuildQuestionCards()
    {
        ClearNodeList(_questionsList, _questionNodes);

        IReadOnlyList<UnderstandQuestionCard> questions = _snapshot.Questions;
        _questionsHeader.Text = questions.Count == 1
            ? "1 THING I AM NOT SURE ABOUT"
            : string.Create(CultureInfo.InvariantCulture, $"QUESTIONS ({questions.Count})");
        _questionsHeader.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            questions.Count > 0 ? EditorHudPalette.Warn : EditorHudPalette.Good);
        _questionsEmptyLabel.Visible = questions.Count == 0;

        float scale = HudScale;
        for (int i = 0; i < questions.Count; i++)
        {
            Control card = BuildQuestionCard(questions[i], scale);
            _questionsList.AddChild(card);
            _questionNodes.Add(card);
        }
    }

    private Control BuildQuestionCard(UnderstandQuestionCard cardData, float scale)
    {
        bool isHighlighted = !string.IsNullOrEmpty(_highlightedTargetKey)
            && (string.Equals(_highlightedTargetKey, cardData.TargetKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(_highlightedTargetKey, cardData.QuestionId, StringComparison.OrdinalIgnoreCase));

        var card = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };

        StyleBoxFlat box = EditorHudStyle.MakePanelBox(scale, raised: true, padH: 8f, padV: 7f);
        box.BorderColor = isHighlighted ? EditorHudPalette.Accent : EditorHudPalette.WithAlpha(EditorHudPalette.Warn, 0.72f);
        box.BorderWidthLeft = EditorHudStyle.Px(3, scale);
        card.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, box);

        var col = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        col.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, scale));
        card.AddChild(col);

        var promptRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        promptRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, scale));
        col.AddChild(promptRow);

        var promptLbl = new Label
        {
            Text = cardData.Prompt,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        promptLbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, scale));
        promptLbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        promptRow.AddChild(promptLbl);

        var showMeBtn = new EditorHudButton("Show me", EditorIconId.ActionSearch, compact: true, scale: scale)
        {
            SizeFlagsVertical = SizeFlags.ShrinkBegin,
            TooltipText = string.Create(
                CultureInfo.InvariantCulture,
                $"Fly camera directly to this spot ({cardData.WorldPos.X:0}, {cardData.WorldPos.Y:0}, {cardData.WorldPos.Z:0})"),
        };
        showMeBtn.Pressed += () =>
        {
            SetHighlight(cardData.TargetKey);
            EmitFlyTo(cardData.FocusTargetPos, cardData.WorldPos);
        };
        promptRow.AddChild(showMeBtn);

        var chipsFlow = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore };
        chipsFlow.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(4, scale));
        chipsFlow.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, scale));
        col.AddChild(chipsFlow);

        for (int i = 0; i < cardData.AnswerChips.Count; i++)
        {
            UnderstandQuestionAnswerChip chip = cardData.AnswerChips[i];
            var btn = new EditorHudButton(chip.Label, icon: null, compact: true, scale: scale)
            {
                IsActive = chip.IsPrimary,
                TooltipText = chip.Ignore
                    ? $"Leave {chip.TargetKey} ignored in procedural decoration (undoable)"
                    : $"Confirm '{chip.Label}' for {chip.TargetKey} (undoable)",
            };
            btn.Pressed += () =>
            {
                SetDecorCorrectionOp op = chip.BuildOp(_document);
                CommitOp(op);
            };
            chipsFlow.AddChild(btn);
        }

        return card;
    }

    private void RebuildQuickCorrectionBar()
    {
        ClearNodeList(_quickChoicesFlow, _quickChoiceNodes);

        if (_selectedTarget is null)
        {
            _quickBarTitle.Text = "THIS IS A…";
            _quickBarClearBtn.Visible = false;
            _quickBarHintLabel.Text = "Click a surface or feature in 3D to override its semantic class in one click.";
            _quickBarHintLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            _quickChoicesFlow.Visible = false;
            return;
        }

        QuickCorrectionTarget target = _selectedTarget;
        _quickBarTitle.Text = string.Create(CultureInfo.InvariantCulture, $"THIS IS A…  {target.DisplayLabel}");
        _quickBarClearBtn.Visible = true;
        _quickBarHintLabel.Text = target.IsIgnored
            ? $"Currently ignored ({target.TargetKey}). Choose a class or Restore:"
            : $"Currently read as {target.CurrentClass} ({target.TargetKey}). Override:";
        _quickBarHintLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
        _quickChoicesFlow.Visible = true;

        IReadOnlyList<QuickCorrectionChoice> choices =
            DecorUnderstandModel.GetQuickCorrectionChoices(target.IsSurface, target.IsIgnored, _colorblind);
        float scale = HudScale;

        for (int i = 0; i < choices.Count; i++)
        {
            QuickCorrectionChoice choice = choices[i];
            bool isCurrent = !choice.Ignore
                && !string.IsNullOrEmpty(choice.OverrideClass)
                && string.Equals(choice.OverrideClass, target.CurrentClass, StringComparison.OrdinalIgnoreCase)
                && !target.IsIgnored;

            var btn = new EditorHudButton(choice.Label, icon: null, compact: true, scale: scale)
            {
                IsActive = isCurrent,
                TooltipText = choice.OverrideClass.Length > 0
                    ? $"Reclassify {target.TargetKey} as {choice.Label} (single undoable op)"
                    : (choice.Ignore ? $"Ignore {target.TargetKey} in decoration" : $"Restore {target.TargetKey}"),
            };
            btn.Pressed += () =>
            {
                SetDecorCorrectionOp op = choice.OverrideClass.Length > 0
                    ? DecorUnderstandModel.BuildReclassifyFeatureOp(_document, target.TargetKey, choice.OverrideClass)
                    : DecorUnderstandModel.BuildIgnoreTargetOp(_document, target.TargetKey, choice.Ignore);
                CommitOp(op);
            };
            _quickChoicesFlow.AddChild(btn);
            _quickChoiceNodes.Add(btn);
        }
    }

    // =============================================================================================
    //  Panel Chrome & Scaling
    // =============================================================================================

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (!_initialized)
            return;

        float s = HudScale;
        float w = EditorHudStyle.Px(BaseWidthPx, s);
        float rightMargin = EditorHudStyle.Px(RightMarginPx, s);
        float topOffset = EditorHudStyle.Px(TopOffsetPx, s);

        CustomMinimumSize = new Vector2(w, 0f);
        OffsetRight = -rightMargin;
        OffsetLeft = -(rightMargin + w);
        OffsetTop = topOffset;

        _summaryLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));

        _toolbarRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _rereadBtn.HudScale = s;
        _colorblindBtn.HudScale = s;

        _cutawayBox.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: true, padH: 7f, padV: 5f));
        _cutawayCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _cutawayTopRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _cutawayToggle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
        _cutawayValueLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));

        ApplyHeaderFont(_legendHeader, s);
        _legendFlow.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(4, s));
        _legendFlow.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, s));

        _scroll.CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(BaseScrollHeightPx, s));
        _scrollContent.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _roomsList.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        _questionsList.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));

        ApplyHeaderFont(_roomsHeader, s);
        ApplyHeaderFont(_questionsHeader, s);
        _roomsEmptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
        _roomsEmptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _questionsEmptyLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
        _questionsEmptyLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Good);

        _quickBarBox.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: true, padH: 7f, padV: 6f));
        _quickBarCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _quickBarHeaderRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        ApplyHeaderFont(_quickBarTitle, s);
        _quickBarClearBtn.HudScale = s;
        _quickBarHintLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s));
        _quickChoicesFlow.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(4, s));
        _quickChoicesFlow.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(4, s));

        _proceedBtn.HudScale = s;

        if (_hasBuiltOnce)
        {
            RebuildLegend();
            RebuildRoomRows();
            RebuildQuestionCards();
            RebuildQuickCorrectionBar();
        }
    }

    private string ResolveFingerprint(InterpretedMap? map)
    {
        if (map is null)
        {
            _cachedMapRef = null;
            _cachedMapFingerprint = string.Empty;
            return string.Empty;
        }

        if (ReferenceEquals(map, _cachedMapRef))
            return _cachedMapFingerprint;

        _cachedMapRef = map;
        _cachedMapFingerprint = map.ComputeFingerprint();
        return _cachedMapFingerprint;
    }

    private static Label MakeSectionHeader(string text, Color color)
    {
        var lbl = new Label
        {
            Text = text,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        return lbl;
    }

    private static void ApplyHeaderFont(Label lbl, float scale)
    {
        lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, scale));
        if (EditorHudStyle.BoldFont is { } bold)
            lbl.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
    }

    private static void ClearNodeList(Node parent, List<Control> nodes)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            Control node = nodes[i];
            if (GodotObject.IsInstanceValid(node))
            {
                if (node.GetParent() == parent)
                    parent.RemoveChild(node);
                node.QueueFree();
            }
        }
        nodes.Clear();
    }

    private static Color ToGodotColor(UnderstandRgba c) => new(c.R, c.G, c.B, c.A);
}
