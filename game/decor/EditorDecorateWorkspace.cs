using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Decor;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Lighting;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Decor;

/// <summary>
/// Unified top-level Decorate workspace Control container mounted inside <see cref="EditorHudShell"/>
/// when <see cref="EditorHudShell.ActiveWorkspace"/> is <see cref="EditorWorkspace.Decorate"/> (<c>F8</c>).
///
/// <para>Coordinates all four steps plus the D21 Style Editor over one shared <see cref="VmapDocument"/>:</para>
/// <list type="number">
///   <item><b>Top 4-Step Pipeline Bar</b> (<c>1 Understand</c> · <c>2 Style</c> · <c>3 Refine</c> · <c>4 Finish</c>)
///     with global quick-compare chips (<c>Hold C</c>, <c>V Split</c>, <c>Solid</c>, <c>Style Editor</c>).</item>
///   <item><b>Step 1 — Understand</b> (<see cref="EditorDecorUnderstandPanel"/>, backlog D10).</item>
///   <item><b>Step 2 — Style</b> (<see cref="EditorDecorStylePanel"/>, backlog D15).</item>
///   <item><b>Step 3 — Refine &amp; Mask Paint</b> (<see cref="EditorDecorRefinePanel"/>, backlog D16 &amp; D3).</item>
///   <item><b>Step 4 — Finish &amp; Compare</b> (<see cref="EditorDecorFinishPanel"/>, backlog D15).</item>
///   <item><b>D21 Make-Your-Own Style Editor</b> (<see cref="EditorStyleEditorPanel"/>).</item>
/// </list>
///
/// <para>Strictly event-driven and change-gated: zero <c>_Process</c> nodes and zero raw string-keyed Godot
/// APIs (<c>XG0001</c> clean). Emits <see cref="SolutionChanged"/>, <see cref="UnderstandStateChanged"/>,
/// <see cref="CompareModeRequested"/>, and <see cref="SolidViewRequested"/> so the host renderer and
/// <see cref="EditorDecorUnderstandOverlay"/> stay cleanly decoupled.</para>
/// </summary>
public sealed partial class EditorDecorateWorkspace : Control
{
    private const float PipelineBarTopPx = EditorTopBar.BaseHeight + 6f;
    private const float StepPanelTopOffsetPx = 86f;

    private readonly CenterContainer _pipelineAnchor;
    private readonly EditorHudPanel _pipelineBar;
    private readonly HBoxContainer _pipelineRow;
    private readonly EditorSegmentedControl _stepControl;
    private readonly VSeparator _pipelineSep;
    private readonly EditorHudButton _quickHoldCompareBtn;
    private readonly EditorHudButton _quickSplitBtn;
    private readonly EditorHudButton _quickSolidBtn;
    private readonly EditorHudButton _quickStyleEditorBtn;
    private readonly EditorHudButton _atmosphereBtn;
    private bool _atmosphereOpen;

    private Action<string>? _commandSink;
    private Func<IVmapOp, bool>? _applyOpSink;
    private Action<NVec3, NVec3>? _flyToCallback;
    private Action<string, EditorTone>? _toastCallback;

    private float _hudScale = 1f;
    private bool _interactive = true;
    private bool _catalogLoaded;
    private DecorThemeCatalog _catalog = DecorThemeCatalog.Empty;
    private DecorThemePack? _liveDraftTheme;
    private string _liveDraftHash = string.Empty;

    private VmapDocument? _document;
    private EditorController? _controller;
    private InterpretedMap? _interpretedMap;
    private DecorFieldSampler? _fieldSampler;
    private DecorPreviewQueue? _preview;
    private DecorInterpretJob? _interpreting;
    private DecorInterpretJob.Result? _interpreted;
    private bool _previewFailed;
    private DecorSolution? _solution;

    // Change-gating keys
    private VmapDocument? _interpretedDoc;
    private int _interpretedGeomVer = -1;
    private uint _interpretedBlockVer = uint.MaxValue;
    private int _interpretedCorrectionsHash = int.MinValue;
    private string _interpretedMapFp = string.Empty;
    private bool _forceReinterpret;

    private VmapDocument? _solvedDoc;
    private string _solvedMapFp = string.Empty;
    private uint _solvedDecorVer = uint.MaxValue;
    private string _solvedSky = string.Empty;   // the light the map's sky gives it, which a theme uses for its daylight
    private string _solvedDraftHash = string.Empty;
    private float _solvedReliefLimit = -1f;
    private int? _pendingRoomSolveId;
    private bool _forceResolve;
    internal bool MaintainLighting { get; set; }
    internal bool LightingPending => _interpreting != null || _preview?.Pending == true || _hiddenRefreshAt != 0;
    private ulong _hiddenRefreshAt;
    private (int Geometry, uint Blocks, uint Decor, string Sky) _hiddenRequest;
    private bool _wasMaintained;

    internal void OpenSavedLighting(EditorController controller, DecorSolution solution)
    {
        if (controller.Document is not { } doc) return;
        _solvedDoc = doc;
        _interpretedGeomVer = controller.GeometryVersion;
        _interpretedBlockVer = doc.Blocks.BlockVersion;
        _solvedDecorVer = doc.Decor.DecorVersion;
        _solvedSky = SkyBake.Signature(doc);
        _solution = solution;
        SolutionChanged?.Invoke(solution, null);
    }

    private bool _lastUnderstandVisible;
    private float _lastUnderstandCutaway = float.NaN;
    private bool _lastUnderstandColorblind;
    private string _lastUnderstandHighlight = "\0";
    private string _lastUnderstandMapFp = "\0";

    public EditorDecorateWorkspace()
    {
        Name = "EditorDecorateWorkspace";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        State = new DecorWorkspaceState();

        // =========================================================================
        //  Top 4-Step Pipeline Bar + Quick Compare / Style Editor Strip
        // =========================================================================
        _pipelineAnchor = new CenterContainer
        {
            Name = "DecorPipelineAnchor",
            MouseFilter = MouseFilterEnum.Ignore,
            AnchorLeft = 0f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 0f,
            GrowVertical = GrowDirection.End,
        };
        AddChild(_pipelineAnchor);

        _pipelineBar = new EditorHudPanel
        {
            PanelId = "decor.pipeline",
            Name = "DecorPipelineBar",
        };
        _pipelineBar.SetRaised(true);
        _pipelineAnchor.AddChild(_pipelineBar);

        _pipelineRow = new HBoxContainer
        {
            Name = "PipelineRow",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _pipelineBar.Body.AddChild(_pipelineRow);

        _stepControl = new EditorSegmentedControl
        {
            Name = "DecorStepSegments",
            HudScale = _hudScale,
        };
        _stepControl.SetItems(new[]
        {
            new EditorSegmentItem(DecorWorkspaceModel.StepToken(DecorateStep.Understand), "1 Understand", EditorIconId.ActionSearch,
                Tooltip: "Step 1: Inspect rooms, doorways, pillars, and answer map-reading questions"),
            new EditorSegmentItem(DecorWorkspaceModel.StepToken(DecorateStep.Style), "2 Style", EditorIconId.WorkspaceDecorate,
                Tooltip: "Step 2: Browse the style gallery, pick variants, roll seeds, and tune 6 live dials"),
            new EditorSegmentItem(DecorWorkspaceModel.StepToken(DecorateStep.Refine), "3 Refine", EditorIconId.ToolPaint,
                Tooltip: "Step 3: Inspect/swap/pin/freeze individual pieces, override rooms, and paint wear/moss masks"),
            new EditorSegmentItem(DecorWorkspaceModel.StepToken(DecorateStep.Finish), "4 Finish", EditorIconId.StatusOk,
                Tooltip: "Step 4: Compare before/after, verify collision parity, bake or playtest"),
        });
        _stepControl.Select(DecorWorkspaceModel.StepToken(State.ActiveStep), notify: false);
        _stepControl.SelectionChanged += OnPipelineStepClicked;
        _pipelineRow.AddChild(_stepControl);

        _pipelineSep = new VSeparator
        {
            MouseFilter = MouseFilterEnum.Ignore,
            CustomMinimumSize = new Vector2(1f, 18f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _pipelineRow.AddChild(_pipelineSep);

        _quickHoldCompareBtn = new EditorHudButton("Original", icon: null, keyHint: "C", compact: true, scale: _hudScale)
        {
            Name = "QuickHoldCompareButton",
            TooltipText = "Hold to compare with the original undecorated map (C)",
        };
        _quickHoldCompareBtn.ButtonDown += () => SetHoldCompareOriginal(true);
        _quickHoldCompareBtn.ButtonUp += () => SetHoldCompareOriginal(false);
        _pipelineRow.AddChild(_quickHoldCompareBtn);

        _quickSplitBtn = new EditorHudButton("Split", icon: null, keyHint: "V", compact: true, scale: _hudScale)
        {
            Name = "QuickSplitCompareButton",
            TooltipText = "Toggle before/after split-screen wipe (V)",
        };
        _quickSplitBtn.Pressed += ToggleSplitCompare;
        _pipelineRow.AddChild(_quickSplitBtn);

        _quickSolidBtn = new EditorHudButton("Solid", EditorIconId.ToolBrush, compact: true, scale: _hudScale)
        {
            Name = "QuickSolidViewButton",
            TooltipText = "Toggle 'What is solid' collision parity view",
        };
        _quickSolidBtn.Pressed += () => SetSolidView(!State.SolidViewEnabled);
        _pipelineRow.AddChild(_quickSolidBtn);

        _quickStyleEditorBtn = new EditorHudButton("Style Editor", EditorIconId.ModeCreate, compact: true, scale: _hudScale)
        {
            Name = "QuickStyleEditorButton",
            TooltipText = "Open the D21 'Make your own style' editor",
        };
        _quickStyleEditorBtn.Pressed += ToggleStyleEditor;
        _pipelineRow.AddChild(_quickStyleEditorBtn);

        _atmosphereBtn = new EditorHudButton("Sky & Weather", EditorIconId.SkyWeather, compact: true, scale: _hudScale)
        {
            Name = "AtmosphereButton",
            TooltipText = "Choose and adjust the sky and the weather of this map",
        };
        _atmosphereBtn.Pressed += () => CommandSink?.Invoke("editor_atmosphere");
        _pipelineRow.AddChild(_atmosphereBtn);

        // =========================================================================
        //  Mounted Step 1–4 Panels + D21 Style Editor
        // =========================================================================
        UnderstandPanel = new EditorDecorUnderstandPanel();
        UnderstandPanel.RereadRequested += OnUnderstandRereadRequested;
        UnderstandPanel.CutawayChanged += (_, _) => EmitUnderstandStateIfChanged();
        UnderstandPanel.ColorblindChanged += _ => EmitUnderstandStateIfChanged();
        UnderstandPanel.HighlightChanged += _ => EmitUnderstandStateIfChanged();
        UnderstandPanel.ProceedToStyleRequested += () => SetStep(DecorateStep.Style);
        UnderstandPanel.CorrectionCommitted += _ =>
        {
            _forceReinterpret = true;
            RefreshLiveIfVisible();
        };
        AddChild(UnderstandPanel);

        StylePanel = new EditorDecorStylePanel();
        StylePanel.OpSubmitted += op => CommitDecorOp(op, roomScopeHint: null);
        StylePanel.OpenStyleEditorRequested += pack => OpenStyleEditor(pack);
        StylePanel.ProceedToRefineRequested += () => SetStep(DecorateStep.Refine);
        AddChild(StylePanel);

        RefinePanel = new EditorDecorRefinePanel();
        RefinePanel.OpSubmitted += (op, roomHint) => CommitDecorOp(op, roomHint);
        RefinePanel.FlyToRequested += (pos, look) => _flyToCallback?.Invoke(pos, look);
        RefinePanel.ProceedToFinishRequested += () => SetStep(DecorateStep.Finish);
        AddChild(RefinePanel);

        FinishPanel = new EditorDecorFinishPanel();
        FinishPanel.OpSubmitted += op => CommitDecorOp(op, roomScopeHint: null);
        FinishPanel.HoldOriginalChanged += SetHoldCompareOriginal;
        FinishPanel.SplitCompareToggled += enabled => SetSplitCompare(enabled);
        FinishPanel.SplitPositionChanged += SetSplitCompareX;
        FinishPanel.SolidViewToggled += SetSolidView;
        FinishPanel.OpenStyleEditorRequested += pack => OpenStyleEditor(pack);
        FinishPanel.PlaytestRequested += () => _commandSink?.Invoke("editor_workspace play");
        AddChild(FinishPanel);

        StyleEditorPanel = new EditorStyleEditorPanel();
        StyleEditorPanel.ThemeDraftChanged += OnStyleEditorDraftChanged;
        StyleEditorPanel.ThemeSaved += OnStyleEditorThemeSaved;
        StyleEditorPanel.Closed += OnStyleEditorClosed;
        AddChild(StyleEditorPanel);

        ApplyChrome();
    }

    // =============================================================================================
    //  Public Child Panels, State & Integration Callbacks/Events
    // =============================================================================================

    public DecorWorkspaceState State { get; }
    public DecorateStep ActiveStep => State.ActiveStep;
    public DecorThemeCatalog Catalog => _catalog;
    public InterpretedMap? InterpretedMap => _interpretedMap;
    public DecorSolution? CurrentSolution => _solution;

    public EditorDecorUnderstandPanel UnderstandPanel { get; }
    public EditorDecorStylePanel StylePanel { get; }
    public EditorDecorRefinePanel RefinePanel { get; }
    public EditorDecorFinishPanel FinishPanel { get; }
    public EditorStyleEditorPanel StyleEditorPanel { get; }

    public bool IsStyleEditorOpen => StyleEditorPanel.IsOpen;

    public bool HasTextInputFocus
    {
        get
        {
            if (!Visible)
                return false;
            if (UnderstandPanel.Visible && UnderstandPanel.HasTextInputFocus)
                return true;
            if (StylePanel.Visible && StylePanel.HasTextInputFocus)
                return true;
            if (RefinePanel.Visible && RefinePanel.HasTextInputFocus)
                return true;
            if (FinishPanel.Visible && FinishPanel.HasTextInputFocus)
                return true;
            if (StyleEditorPanel.IsOpen && StyleEditorPanel.IsInsideTree()
                && StyleEditorPanel.GetViewport()?.GuiGetFocusOwner() is Control focused
                && focused is LineEdit or TextEdit
                && StyleEditorPanel.IsAncestorOf(focused))
            {
                return true;
            }
            return false;
        }
    }

    public Action<string>? CommandSink
    {
        get => _commandSink;
        set => _commandSink = value;
    }

    public Func<IVmapOp, bool>? ApplyOpSink
    {
        get => _applyOpSink;
        set
        {
            _applyOpSink = value;
            UnderstandPanel.ApplyOpSink = value;
        }
    }

    public Action<NVec3, NVec3>? FlyToCallback
    {
        get => _flyToCallback;
        set
        {
            _flyToCallback = value;
            UnderstandPanel.FlyToCallback = value;
        }
    }

    public Action<string, EditorTone>? ToastCallback
    {
        get => _toastCallback;
        set => _toastCallback = value;
    }

    /// <summary>Raised whenever the solved procedural <see cref="DecorSolution"/> updates (or clears to null).</summary>
    internal event Action<DecorSolution?, DecorRenderer.Prepared?>? SolutionChanged;

    /// <summary>
    /// Raised whenever Step 1 Understand overlay visibility, interpreted map, cutaway Z, colour-blind flag,
    /// or highlighted target key changes — connects directly to <see cref="EditorDecorUnderstandOverlay.Sync"/>.
    /// </summary>
    public event Action<InterpretedMap?, bool, float, bool, string?>? UnderstandStateChanged;

    /// <summary>Raised when Hold-C original compare or V split-wipe changes: <c>(mode, splitX)</c>.</summary>
    public event Action<string, float>? CompareModeRequested;

    /// <summary>Raised when the D14 "What is solid" collision parity view toggles.</summary>
    public event Action<bool>? SolidViewRequested;

    /// <summary>Raised whenever the D21 <see cref="StyleEditorPanel"/> opens or closes.</summary>
    public event Action<bool>? StyleEditorOpenChanged;

    // =============================================================================================
    //  Catalog Loading & Public Workspace Actions
    // =============================================================================================

    /// <summary>Load or reload all shipped (<c>data/decor/themes</c>) and user (<c>decor/themes</c>) <c>.vtheme</c> packs.</summary>
    public DecorThemeCatalog ReloadCatalog(IEnumerable<string>? directories = null)
    {
        IEnumerable<string> dirs = directories ?? GetDefaultThemeDirectories();
        _catalog = DecorThemeCatalog.LoadFromDirectories(dirs);
        _catalogLoaded = true;
        if (_catalog.LoadErrors.Count > 0)
            Log.Warn($"decor catalog: loaded {_catalog.Packs.Count} style(s) with {_catalog.LoadErrors.Count} error(s)");
        return _catalog;
    }

    /// <summary>Switch the active Decorate pipeline step (1 Understand .. 4 Finish).</summary>
    public void SetStep(DecorateStep step)
    {
        State.SetStep(step);
        _stepControl.Select(DecorWorkspaceModel.StepToken(State.ActiveStep), notify: false);
        SyncVisiblePanels();
        EmitUnderstandStateIfChanged();
    }

    /// <summary>Parse a step name or number (<c>1..4</c>, <c>understand|style|refine|finish</c>) and activate it.</summary>
    public bool TrySetStepFromToken(string? token)
    {
        if (!DecorWorkspaceModel.TryParseStep(token, out DecorateStep parsed))
            return false;
        SetStep(parsed);
        return true;
    }

    /// <summary>Select a theme (and optional variant) via console command as one undoable op.</summary>
    public bool TrySelectTheme(string themeId, string? variantId = null)
    {
        EnsureCatalogLoaded();
        if (_document is null || string.IsNullOrWhiteSpace(themeId))
            return false;
        if (!_catalog.TryGetById(themeId.Trim(), out DecorThemePack pack))
            return false;
        string? resolvedVar = string.IsNullOrWhiteSpace(variantId)
            ? pack.DefaultVariant?.Id
            : variantId.Trim();
        SetDecorStateOp op = DecorWorkspaceModel.BuildSelectThemeOp(_document, pack.Id, resolvedVar, pack);
        return ApplyOpSink?.Invoke(op) == true;
    }

    /// <summary>Open the D21 Style Editor cloned from <paramref name="sourceTheme"/> (or active theme / blank template).</summary>
    public void OpenStyleEditor(DecorThemePack? sourceTheme = null)
    {
        EnsureCatalogLoaded();
        DecorThemePack? source = sourceTheme ?? ResolveActiveTheme();
        if (source is not null)
            StyleEditorPanel.OpenClone(source);
        else
            StyleEditorPanel.OpenBlank();

        State.StyleEditorOpen = StyleEditorPanel.IsOpen;
        _quickStyleEditorBtn.IsActive = State.StyleEditorOpen;
        StyleEditorOpenChanged?.Invoke(State.StyleEditorOpen);
    }

    /// <summary>Close the D21 Style Editor if open.</summary>
    public void CloseStyleEditor()
    {
        if (!StyleEditorPanel.IsOpen)
            return;
        StyleEditorPanel.Close();
    }

    /// <summary>Toggle the D21 Style Editor open or closed.</summary>
    public void ToggleStyleEditor()
    {
        if (StyleEditorPanel.IsOpen)
            CloseStyleEditor();
        else
            OpenStyleEditor();
    }

    /// <summary>Engage or release Hold-C original map comparison.</summary>
    public void SetHoldCompareOriginal(bool held)
    {
        if (State.HoldCompareOriginal == held)
            return;
        State.HoldCompareOriginal = held;
        _quickHoldCompareBtn.IsActive = held;
        CompareModeRequested?.Invoke(State.EffectiveCompareModeToken, State.SplitCompareX);
        SyncVisiblePanels();
    }

    /// <summary>Toggle V split-screen before/after wipe.</summary>
    public void ToggleSplitCompare() => SetSplitCompare(!State.SplitCompareEnabled);

    /// <summary>Enable or disable V split-screen before/after wipe.</summary>
    public void SetSplitCompare(bool enabled)
    {
        if (State.SplitCompareEnabled == enabled)
            return;
        State.SplitCompareEnabled = enabled;
        _quickSplitBtn.IsActive = enabled;
        CompareModeRequested?.Invoke(State.EffectiveCompareModeToken, State.SplitCompareX);
        SyncVisiblePanels();
    }

    /// <summary>Adjust the horizontal split-wipe position (<c>0.05..0.95</c>).</summary>
    public void SetSplitCompareX(float splitX)
    {
        State.SplitCompareX = splitX;
        CompareModeRequested?.Invoke(State.EffectiveCompareModeToken, State.SplitCompareX);
    }

    /// <summary>Toggle the D14 "What is solid" collision parity diagnostic view.</summary>
    public void SetSolidView(bool enabled)
    {
        if (State.SolidViewEnabled == enabled)
            return;
        State.SolidViewEnabled = enabled;
        _quickSolidBtn.IsActive = enabled;
        SolidViewRequested?.Invoke(enabled);
        SyncVisiblePanels();
    }

    /// <summary>Re-roll the active map (or selected room in Step 3) deterministic seed (wired to <c>R</c>).</summary>
    public void RerollActiveSeed()
    {
        if (_document is null)
            return;

        if (State.ActiveStep == DecorateStep.Refine && State.SelectedRoomId > 0)
        {
            CommitDecorOp(DecorWorkspaceModel.BuildRerollRoomSeedOp(_document, State.SelectedRoomId), State.SelectedRoomId);
            return;
        }

        int nextSeed = DecorWorkspaceModel.ComputeNextRollSeed(_document.Decor.Recipe.Seed);
        CommitDecorOp(DecorWorkspaceModel.BuildRollSeedOp(_document, nextSeed), roomScopeHint: null);
    }

    /// <summary>Toggle pin state on the currently selected piece in Step 3 (wired to <c>P</c>).</summary>
    public void TogglePinSelectedPiece()
    {
        if (_document is null || string.IsNullOrWhiteSpace(State.SelectedPieceId))
            return;

        DecorSolvedPiece? piece = DecorWorkspaceModel.FindPieceById(_solution, State.SelectedPieceId);
        bool nextPinned = !(piece?.IsPinned ?? false);
        CommitDecorOp(DecorWorkspaceModel.BuildPinPieceOp(_document, State.SelectedPieceId, nextPinned), piece?.RoomId);
    }

    /// <summary>Select a solved piece by permanent ID and focus it in Step 3 Refine.</summary>
    public void SelectPieceById(string? pieceId)
    {
        State.SelectedPieceId = string.IsNullOrWhiteSpace(pieceId) ? null : pieceId.Trim();
        DecorSolvedPiece? found = DecorWorkspaceModel.FindPieceById(_solution, State.SelectedPieceId);
        if (found is not null && found.RoomId > 0)
            State.SelectedRoomId = found.RoomId;
        SyncVisiblePanels();
    }

    /// <summary>Select the nearest generated piece to a 3D world-space hit point (Quake Z-up).</summary>
    public DecorSolvedPiece? SelectPieceAt(NVec3 worldPos, float maxDistance = 64f)
    {
        DecorSolvedPiece? hit = DecorWorkspaceModel.FindPieceAt(_solution, worldPos, maxDistance);
        SelectPieceById(hit?.PieceId);
        return hit;
    }

    /// <summary>
    /// Stamp the active D3 painted mask brush (<see cref="DecorWorkspaceState.ActiveMaskBrush"/>) at
    /// <paramref name="worldPos"/> as ONE atomic undoable op, triggering immediate per-room re-solve.
    /// </summary>
    public bool ApplyMaskStrokeAt(NVec3 worldPos, int? roomId = null, string? targetKey = null)
    {
        if (_document is null || State.ActiveMaskBrush == DecorMaskBrushKind.None)
            return false;

        int? resolvedRoomId = roomId ?? DecorWorkspaceModel.FindRoomAtPoint(_interpretedMap, worldPos)?.Id;
        SetDecorStateOp op = DecorWorkspaceModel.BuildPaintDecorMaskOp(
            _document,
            State.ActiveMaskBrush,
            worldPos,
            State.MaskBrushRadius,
            State.MaskBrushStrength,
            roomId: resolvedRoomId,
            targetKey: targetKey);
        return CommitDecorOp(op, resolvedRoomId);
    }

    // =============================================================================================
    //  HUD Shell Lifecycle & Input Routing
    // =============================================================================================

    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        _pipelineBar.ApplyHudScale(_hudScale);
        UnderstandPanel.ApplyHudScale(_hudScale);
        StylePanel.ApplyHudScale(_hudScale);
        RefinePanel.ApplyHudScale(_hudScale);
        FinishPanel.ApplyHudScale(_hudScale);
        StyleEditorPanel.ApplyHudScale(_hudScale);
        ApplyChrome();
    }

    public void RefreshChrome()
    {
        _pipelineBar.RefreshChrome();
        UnderstandPanel.RefreshChrome();
        StylePanel.RefreshChrome();
        RefinePanel.RefreshChrome();
        FinishPanel.RefreshChrome();
        StyleEditorPanel.RefreshChrome();
        ApplyChrome();
    }

    public void SetInteractive(bool interactive)
    {
        _interactive = interactive;
        _pipelineBar.SetInteractive(interactive);
        UnderstandPanel.SetInteractive(interactive);
        StylePanel.SetInteractive(interactive);
        RefinePanel.SetInteractive(interactive);
        FinishPanel.SetInteractive(interactive);
        if (StyleEditorPanel.IsOpen)
            StyleEditorPanel.SetInteractive(true);
    }

    public bool IsPointOverInteractiveChrome(Vector2 screenPos)
    {
        if (!Visible)
            return false;
        if (StyleEditorPanel.IsOpen && StyleEditorPanel.ContainsPoint(screenPos))
            return true;
        if (_pipelineBar.ContainsPoint(screenPos))
            return true;
        if (UnderstandPanel.Visible && UnderstandPanel.ContainsPoint(screenPos))
            return true;
        if (StylePanel.Visible && StylePanel.ContainsPoint(screenPos))
            return true;
        if (RefinePanel.Visible && RefinePanel.ContainsPoint(screenPos))
            return true;
        if (FinishPanel.Visible && FinishPanel.ContainsPoint(screenPos))
            return true;
        return false;
    }

    /// <summary>Route Escape cleanly: closes Style Editor first, then active mask brush / split compare / piece pick.</summary>
    public bool HandleEscape()
    {
        if (!Visible)
            return false;

        if (StyleEditorPanel.IsOpen)
        {
            CloseStyleEditor();
            return true;
        }

        if (State.ActiveMaskBrush != DecorMaskBrushKind.None)
        {
            State.ActiveMaskBrush = DecorMaskBrushKind.None;
            SyncVisiblePanels();
            return true;
        }

        if (State.HoldCompareOriginal)
        {
            SetHoldCompareOriginal(false);
            return true;
        }

        if (State.SplitCompareEnabled)
        {
            SetSplitCompare(false);
            return true;
        }

        if (State.SolidViewEnabled)
        {
            SetSolidView(false);
            return true;
        }

        if (!string.IsNullOrEmpty(State.SelectedPieceId))
        {
            SelectPieceById(null);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Change-gated per-frame sync driven by <see cref="EditorHudShell"/> (zero <c>_Process</c> overhead).
    /// Lazily loads themes, re-interprets map geometry only on change, re-solves full or single-room
    /// solutions on recipe change, and syncs the active step panel.
    /// </summary>
    public void Sync(
        bool visible,
        EditorController? controller,
        CvarService? cvars,
        Camera3D? camera = null)
    {
        _ = camera; // Reserved for future room-under-camera auto-focus without breaking signature.

        var doc = controller?.Document;
        bool clearLighting = _wasMaintained && !MaintainLighting;
        _wasMaintained = MaintainLighting;
        if (!visible || controller == null || doc == null)
        {
            if (StyleEditorPanel.IsOpen)
                CloseStyleEditor();
            if (State.HoldCompareOriginal || State.SplitCompareEnabled || State.SolidViewEnabled)
            {
                bool hadCompare = State.HoldCompareOriginal || State.SplitCompareEnabled;
                bool hadSolid = State.SolidViewEnabled;
                State.ResetTransientTools();
                _quickHoldCompareBtn.IsActive = false;
                _quickSplitBtn.IsActive = false;
                _quickSolidBtn.IsActive = false;
                if (hadCompare) CompareModeRequested?.Invoke("decorated", State.SplitCompareX);
                if (hadSolid) SolidViewRequested?.Invoke(false);
            }
            if (Visible)
                Visible = false;
            UnderstandPanel.Visible = false;
            StylePanel.Visible = false;
            RefinePanel.Visible = false;
            FinishPanel.Visible = false;
            EmitUnderstandStateIfChanged();
            // A mapper can switch to Play while a large map is still generating. Publish
            // only to the original, unchanged document, never to its replacement.
            if (clearLighting)
            {
                _interpreting = null;
                _preview = null;
                _solution = null;
                _forceReinterpret = true;
                SolutionChanged?.Invoke(null, null);
            }
            if (_preview?.Pending == true)
            {
                if (controller?.Document is { } current && ReferenceEquals(current, _solvedDoc)
                    && controller.GeometryVersion == _interpretedGeomVer
                    && current.Blocks.BlockVersion == _interpretedBlockVer
                    && current.Decor.DecorVersion == _solvedDecorVer
                    && SkyBake.Signature(current) == _solvedSky)
                    CollectPreview();
                else
                {
                    _preview = null;
                    _forceReinterpret = true;
                    _solution = null;
                    SolutionChanged?.Invoke(null, null);
                }
            }
            // The same goes for a map still being read: finish it, then solve and publish.
            if (_interpreting != null && !ReferenceEquals(doc, _interpretedDoc))
            {
                _interpreting = null;
                _forceReinterpret = true;
            }
            if ((!MaintainLighting && _interpreting == null) || controller == null || doc == null)
            {
                _hiddenRefreshAt = 0;
                return;
            }
            // A saved lighting rig stays visible in Fly and Play. Debounce edits
            // outside F8 before re-interpreting or starting a background solve.
            var key = (controller.GeometryVersion, doc.Blocks.BlockVersion, doc.Decor.DecorVersion, SkyBake.Signature(doc));
            if (ReferenceEquals(doc, _solvedDoc) &&
                key == (_interpretedGeomVer, _interpretedBlockVer, _solvedDecorVer, _solvedSky) && !_forceReinterpret &&
                _interpreting == null)
            {
                _hiddenRefreshAt = 0;
                return;
            }
            if (_hiddenRefreshAt == 0 || _hiddenRequest != key)
            {
                _hiddenRequest = key;
                _hiddenRefreshAt = Godot.Time.GetTicksMsec() + 240;
            }
            if (Godot.Time.GetTicksMsec() < _hiddenRefreshAt) return;
        }

        _hiddenRefreshAt = 0;
        if (visible && !Visible)
            Visible = true;

        _controller = controller;
        _document = doc;
        EnsureCatalogLoaded();

        // 1. Re-interpret map strictly when geometry, blocks, or Step 1 corrections changed.
        int geomVer = controller.GeometryVersion;
        uint blockVer = doc.Blocks.BlockVersion;
        int corrHash = ComputeCorrectionsHash(doc.Decor.Corrections);

        bool changed = _forceReinterpret
            || !ReferenceEquals(doc, _interpretedDoc)
            || geomVer != _interpretedGeomVer
            || blockVer != _interpretedBlockVer
            || corrHash != _interpretedCorrectionsHash;

        // A large map is read on a worker. An edit made meanwhile outdates that reading, so read it again.
        if (_interpreting is { IsCompleted: true } read)
        {
            _interpreting = null;
            if (!changed) AdoptInterpretation(read.Take());
        }

        if (_interpreting is null && (changed || _interpretedMap is null))
        {
            _forceReinterpret = false;
            _interpreted = null;
            _fieldSampler = null;
            // Step 1 keeps showing the previous reading of the same map until the new one arrives.
            if (!ReferenceEquals(doc, _interpretedDoc))
                _interpretedMap = null;
            if (_solution != null || _preview?.Pending == true)
            {
                _solution = null;
                SolutionChanged?.Invoke(null, null);
            }
            _preview = null;
            _interpretedDoc = doc;
            _interpretedGeomVer = geomVer;
            _interpretedBlockVer = blockVer;
            _interpretedCorrectionsHash = corrHash;
            if (DecorInterpretJob.Worthwhile(doc))
            {
                _interpreting = new DecorInterpretJob(doc);
            }
            else
            {
                _interpretedMap = MapInterpreter.Interpret(doc);
                _interpretedMapFp = _interpretedMap.ComputeFingerprint();
                _pendingRoomSolveId = null;
                _forceResolve = true;
            }
        }

        // 2. Re-solve procedural decoration when map, recipe version, draft pack, or fairness setting changes.
        float reliefLimit = ResolveFairnessReliefLimit(cvars);
        string mapFp = _interpretedMapFp;
        uint decorVer = doc.Decor.DecorVersion;
        string draftHash = _liveDraftHash;
        string sky = SkyBake.Signature(doc);

        bool needSolve = _interpreting is null && (_forceResolve
            || !ReferenceEquals(doc, _solvedDoc)
            || !string.Equals(mapFp, _solvedMapFp, StringComparison.Ordinal)
            || decorVer != _solvedDecorVer
            || sky != _solvedSky
            || !string.Equals(draftHash, _solvedDraftHash, StringComparison.Ordinal)
            || MathF.Abs(reliefLimit - _solvedReliefLimit) > 1e-3f);

        if (needSolve)
        {
            _forceResolve = false;
            _previewFailed = false;
            DecorThemePack? theme = ResolveActiveTheme();
            if (theme is null)
            {
                _preview = null;
                _solution = null;
                SolutionChanged?.Invoke(null, null);
            }
            else
            {
                var settings = new DecorFairnessSettings { MaxTouchRelief = reliefLimit };
                int? roomSolveId = _pendingRoomSolveId;
                _pendingRoomSolveId = null;

                bool canRoomSolve = roomSolveId.HasValue
                    && _solution is not null
                    && ReferenceEquals(doc, _solvedDoc)
                    && string.Equals(mapFp, _solvedMapFp, StringComparison.Ordinal)
                    && string.Equals(draftHash, _solvedDraftHash, StringComparison.Ordinal)
                    && sky == _solvedSky
                    && string.Equals(_solution.ThemeId, theme.Id, StringComparison.OrdinalIgnoreCase);

                InterpretedMap interpreted = _interpretedMap!;
                if (interpreted.Surfaces.Count >= 256)
                {
                    _preview ??= _interpreted is { } copy ? new DecorPreviewQueue(copy) : new DecorPreviewQueue(doc, interpreted);
                    // The recipe decides part of the lighting, and the queue's map copy still holds an older one.
                    var lighting = MapLighting.Read(doc);
                    bool reflections = DecorRenderer.MirrorsRooms(lighting) && !doc.Decor.Recipe.KeepCustomLights;
                    _preview.Submit(doc.Decor.Recipe, theme, _catalog, settings,
                        canRoomSolve ? roomSolveId : null, canRoomSolve ? _solution : null,
                        (map, solved) => DecorRenderer.Prepared.Build(solved, map, lighting, reflections, background: true),
                        world: doc.Worldspawn());
                    // Retain the last frame visually, but don't let Refine/Finish use stale geometry.
                    _solution = null;
                }
                else
                {
                    _fieldSampler ??= new DecorFieldSampler(doc, interpreted);
                    _solution = canRoomSolve
                        ? DecorSolver.SolveRoom(doc, interpreted, roomSolveId!.Value, theme, existing: _solution,
                            fields: _fieldSampler, themeCatalog: _catalog, fairnessSettings: settings)
                        : DecorSolver.Solve(doc, interpreted, theme, fields: _fieldSampler,
                            themeCatalog: _catalog, fairnessSettings: settings);
                    SolutionChanged?.Invoke(_solution, null);
                }
            }

            _solvedDoc = doc;
            _solvedMapFp = mapFp;
            _solvedDecorVer = decorVer;
            _solvedSky = sky;
            _solvedDraftHash = draftHash;
            _solvedReliefLimit = reliefLimit;
        }

        CollectPreview();

        // 3. Sync visible step panel & Step 1 overlay state.
        SyncVisiblePanels();
        EmitUnderstandStateIfChanged();
    }

    // =============================================================================================
    //  Internal Coordination Helpers
    // =============================================================================================

    private void AdoptInterpretation(DecorInterpretJob.Result read)
    {
        _interpreted = read;
        _interpretedMap = read.Map;
        _interpretedMapFp = read.Fingerprint;
        _pendingRoomSolveId = null;
        _forceResolve = true;
        if (read.Error is { } error)
        {
            Log.Warn($"Could not read the map for decoration: {error}");
            _toastCallback?.Invoke("Could not read this map's rooms and surfaces", EditorTone.Bad);
        }
    }

    private void CollectPreview()
    {
        if (_preview?.TryTake() is not { } result) return;
        _solution = result.Solution;
        if (result.Error is { } error)
        {
            _previewFailed = true;
            Log.Warn($"Decor preview failed: {error}");
            _toastCallback?.Invoke("Could not generate the style preview", EditorTone.Bad);
        }
        // The renderer repeats the work itself, which costs a pause rather than the picture.
        if (result.PrepareError is { } late) Log.Warn($"Could not prepare the decoration in the background: {late}");
        SolutionChanged?.Invoke(_solution, result.Prepared as DecorRenderer.Prepared);
    }

    private void EnsureCatalogLoaded()
    {
        if (!_catalogLoaded)
            ReloadCatalog();
    }

    private DecorThemePack? ResolveActiveTheme()
    {
        if (_liveDraftTheme is not null)
            return _liveDraftTheme;

        string themeId = _document?.Decor.Recipe.ThemeId ?? string.Empty;
        if (string.IsNullOrWhiteSpace(themeId))
            return null;

        return _catalog.TryGetById(themeId, out DecorThemePack pack) ? pack : null;
    }

    /// <summary>The Sky and Weather panel takes the place of the step panels while it is open.</summary>
    public void SetAtmosphereOpen(bool open)
    {
        if (_atmosphereOpen == open)
            return;
        _atmosphereOpen = open;
        _atmosphereBtn.IsActive = open;
        SyncVisiblePanels();
    }

    private void SyncVisiblePanels()
    {
        if (!Visible)
            return;

        DecorThemePack? activeTheme = ResolveActiveTheme();
        DecorateStep step = State.ActiveStep;

        UnderstandPanel.Sync(_document, _interpretedMap, visible: !_atmosphereOpen && step == DecorateStep.Understand);
        if (step == DecorateStep.Understand)
            UnderstandPanel.OffsetTop = EditorHudStyle.Px(StepPanelTopOffsetPx, _hudScale);

        StylePanel.Sync(_document, _catalog, activeTheme, _solution, visible: !_atmosphereOpen && step == DecorateStep.Style,
            generating: _interpreting != null || _preview?.Pending == true, failed: _previewFailed);
        RefinePanel.Sync(_document, _interpretedMap, _catalog, activeTheme, _solution, State, visible: !_atmosphereOpen && step == DecorateStep.Refine);
        FinishPanel.Sync(_document, _interpretedMap, activeTheme, _solution, State, visible: !_atmosphereOpen && step == DecorateStep.Finish);
    }

    private void RefreshLiveIfVisible()
    {
        if (Visible && _controller is not null)
            Sync(visible: true, _controller, Menu.MenuState.Cvars, camera: null);
    }

    private bool CommitDecorOp(IVmapOp op, int? roomScopeHint)
    {
        if (_document is null)
            return false;

        bool applied = _applyOpSink is not null ? _applyOpSink(op) : op.Apply(_document);
        if (!applied)
            return false;

        _pendingRoomSolveId = roomScopeHint;
        if (op is BakeDecorMaterialsOp bakeOp)
            _toastCallback?.Invoke($"Baked materials onto {bakeOp.BakedFaceCount} brush face(s)", EditorTone.Good);
        else if (op is FreezeDecorPieceOp freezeOp)
            _toastCallback?.Invoke($"Froze piece into {freezeOp.CreatedBrushIds.Count} editable brush(es)", EditorTone.Good);

        RefreshLiveIfVisible();
        return true;
    }

    private void OnPipelineStepClicked(string token)
    {
        if (DecorWorkspaceModel.TryParseStep(token, out DecorateStep step))
            SetStep(step);
    }

    private void OnUnderstandRereadRequested()
    {
        _forceReinterpret = true;
        RefreshLiveIfVisible();
    }

    private void OnStyleEditorDraftChanged(DecorThemePack draft)
    {
        _liveDraftTheme = draft;
        _liveDraftHash = draft.ComputeContentHash();
        _forceResolve = true;
        RefreshLiveIfVisible();
    }

    private void OnStyleEditorThemeSaved(DecorThemePack savedPack, string savedPath)
    {
        _liveDraftTheme = null;
        _liveDraftHash = string.Empty;
        ReloadCatalog();
        if (_document is not null)
        {
            SetDecorStateOp op = DecorWorkspaceModel.BuildSelectThemeOp(_document, savedPack.Id, savedPack.DefaultVariant?.Id, savedPack);
            CommitDecorOp(op, roomScopeHint: null);
        }
        _toastCallback?.Invoke($"Saved style '{savedPack.DisplayName}'", EditorTone.Good);
        Log.Info($"decor: saved custom style '{savedPack.Id}' to '{savedPath}'");
    }

    private void OnStyleEditorClosed()
    {
        _liveDraftTheme = null;
        _liveDraftHash = string.Empty;
        State.StyleEditorOpen = false;
        _quickStyleEditorBtn.IsActive = false;
        _forceResolve = true;
        StyleEditorOpenChanged?.Invoke(false);
        RefreshLiveIfVisible();
    }

    private void EmitUnderstandStateIfChanged()
    {
        bool showOverlay = Visible && State.ActiveStep == DecorateStep.Understand && _interpretedMap is not null;
        float cutawayZ = UnderstandPanel.EffectiveOverlayCutawayZ;
        bool colorblind = UnderstandPanel.ColorblindPalette;
        string? highlight = UnderstandPanel.HighlightedTargetKey;
        string hlKey = highlight ?? string.Empty;
        string mapFp = _interpretedMap is not null ? _interpretedMapFp : string.Empty;

        bool cutawayChanged = float.IsFinite(_lastUnderstandCutaway) != float.IsFinite(cutawayZ)
            || (float.IsFinite(cutawayZ) && MathF.Abs(_lastUnderstandCutaway - cutawayZ) >= 0.25f);

        if (showOverlay == _lastUnderstandVisible
            && !cutawayChanged
            && colorblind == _lastUnderstandColorblind
            && string.Equals(hlKey, _lastUnderstandHighlight, StringComparison.Ordinal)
            && string.Equals(mapFp, _lastUnderstandMapFp, StringComparison.Ordinal))
        {
            return;
        }

        _lastUnderstandVisible = showOverlay;
        _lastUnderstandCutaway = cutawayZ;
        _lastUnderstandColorblind = colorblind;
        _lastUnderstandHighlight = hlKey;
        _lastUnderstandMapFp = mapFp;

        UnderstandStateChanged?.Invoke(_interpretedMap, showOverlay, cutawayZ, colorblind, highlight);
    }

    private void ApplyChrome()
    {
        float s = _hudScale;
        _pipelineAnchor.OffsetTop = EditorHudStyle.Px(PipelineBarTopPx, s);
        _pipelineAnchor.OffsetBottom = _pipelineAnchor.OffsetTop;
        _pipelineRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        _stepControl.HudScale = s;
        _quickHoldCompareBtn.HudScale = s;
        _quickSplitBtn.HudScale = s;
        _quickSolidBtn.HudScale = s;
        _quickStyleEditorBtn.HudScale = s;
        _atmosphereBtn.HudScale = s;
        UnderstandPanel.OffsetTop = EditorHudStyle.Px(StepPanelTopOffsetPx, s);
    }

    private static IEnumerable<string> GetDefaultThemeDirectories()
    {
        string shipped = Path.Combine(DataPaths.ContentRoot, "decor", "themes");
        string user = Path.Combine(UserPaths.GameDir, "decor", "themes");
        return new[] { shipped, user };
    }

    private static float ResolveFairnessReliefLimit(CvarService? cvars)
    {
        if (cvars is not null && cvars.Has(EditorCvarRegistry.CvarDecorReliefLimit))
        {
            float v = cvars.GetFloat(EditorCvarRegistry.CvarDecorReliefLimit);
            if (float.IsFinite(v))
                return Math.Clamp(v, 2f, 24f);
        }
        return DecorFairnessSettings.Default.MaxTouchRelief;
    }

    private static int ComputeCorrectionsHash(IReadOnlyList<DecorCorrection> corrections)
    {
        var hc = new HashCode();
        hc.Add(corrections.Count);
        for (int i = 0; i < corrections.Count; i++)
        {
            DecorCorrection c = corrections[i];
            hc.Add(c.TargetKey, StringComparer.Ordinal);
            hc.Add(c.OverrideClass, StringComparer.Ordinal);
            hc.Add(c.RoomName, StringComparer.Ordinal);
            hc.Add(c.RoomRole, StringComparer.Ordinal);
            hc.Add(c.Ignore);
        }
        return hc.ToHashCode();
    }
}
