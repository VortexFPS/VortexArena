using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Simulation;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Hud;
using VortexArena.Game.Vmap;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Wires the Phase 2 R4–R7 Radiant panels (<see cref="EditorRadiantChrome"/>,
/// <see cref="EditorEntityPanel"/>, <see cref="EditorSurfacePanel"/>, and
/// <see cref="EditorRadiantStatusBar"/>) into <see cref="EditorRadiantWorkspace"/>'s
/// chrome, right-dock, and status-strip slots. Zero <c>_Process</c> nodes.
/// </summary>
public sealed partial class EditorRadiantWorkspace
{
    private const string DockTabSurface = "surface";
    private const string DockTabEntity = "entity";

    private EditorRadiantChrome _radiantChrome = null!;
    private VBoxContainer _rightDockWrapper = null!;
    private EditorSegmentedControl _rightDockTabs = null!;
    private EditorEntityPanel? _entityPanel;
    private EditorSurfacePanel _surfacePanel = null!;
    private EditorRadiantStatusBar _radiantStatusBar = null!;

    private Action<string>? _commandSink;
    private Action<NVec3, NVec3>? _flyToCallback;
    private EditorThumbnailCache? _thumbnails;
    private bool _materialsPopulated;
    private string _activeRightDockTab = DockTabSurface;
    private int _lastStatusSelCount = -1;
    private VmapSelectionKind _lastStatusSelKind = VmapSelectionKind.None;
    private string _lastStatusSelSummary = "No selection";

    /// <summary>R4 top menu bar and icon toolbar mounted in Radiant workspace.</summary>
    public EditorRadiantChrome Chrome => _radiantChrome;

    /// <summary>R5 docked entity list and plain-language entity inspector (constructed lazily on first access).</summary>
    public EditorEntityPanel EntityPanel => EnsureEntityPanel();

    private EditorEntityPanel EnsureEntityPanel()
    {
        if (_entityPanel is not null)
            return _entityPanel;
        _entityPanel = new EditorEntityPanel
        {
            ApplyOpSink = _commitOpSink,
            CommandSink = _commandSink,
            EntitySelected = OnEntityListEntrySelected,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Visible = _activeRightDockTab == DockTabEntity,
        };
        _entityPanel.ApplyHudScale(_hudScale);
        _entityPanel.HoverExplanationChanged += OnPanelHoverExplanation;
        _rightDockWrapper.AddChild(_entityPanel);
        return _entityPanel;
    }

    /// <summary>R6 docked surface inspector and embedded T6 texture browser.</summary>
    public EditorSurfacePanel SurfacePanel => _surfacePanel;

    /// <summary>R7 self-explaining Radiant bottom status bar.</summary>
    public EditorRadiantStatusBar RadiantStatusBar => _radiantStatusBar;

    /// <summary>Console command sink forwarded to Radiant chrome, panels, and status bar.</summary>
    public Action<string>? CommandSink
    {
        get => _commandSink;
        set
        {
            _commandSink = value;
            if (_radiantChrome is not null)
                _radiantChrome.CommandSink = value;
            if (_entityPanel is not null)
                _entityPanel.CommandSink = value;
            if (_surfacePanel is not null)
                _surfacePanel.CommandSink = value;
            if (_radiantStatusBar is not null)
                _radiantStatusBar.CommandSink = value;
        }
    }

    /// <summary>Fly-to camera callback used when clicking an entity in the R5 entity list.</summary>
    public Action<NVec3, NVec3>? FlyToCallback
    {
        get => _flyToCallback;
        set => _flyToCallback = value;
    }

    /// <summary>Shared T6 lazy texture thumbnail cache forwarded into the R6 texture browser.</summary>
    public EditorThumbnailCache? Thumbnails
    {
        get => _thumbnails;
        set
        {
            _thumbnails = value;
            if (_surfacePanel is not null)
                _surfacePanel.Thumbnails = value;
        }
    }

    /// <summary>True when any text input inside the docked R5/R6 Radiant panels holds focus.</summary>
    public bool HasTextInputFocus
        => Visible && ((_entityPanel?.HasTextInputFocus ?? false) || (_surfacePanel?.HasTextInputFocus ?? false));

    /// <summary>Populate the embedded R6 texture browser catalog once from the asset system.</summary>
    public void SetAvailableMaterials(IEnumerable<string> materialNames)
    {
        _surfacePanel?.SetMaterials(materialNames);
        _materialsPopulated = true;
    }

    /// <summary>Switch right dock directly to Entity List (<c>L</c>) or Entity Properties (<c>N</c>).</summary>
    public void FocusEntityPanel(bool inspectorTab)
    {
        SelectRightDockTab(DockTabEntity);
        EditorEntityPanel panel = EnsureEntityPanel();
        if (inspectorTab)
            panel.ShowInspector();
        else
            panel.ShowEntityList();
    }

    /// <summary>Switch right dock directly to Surface Inspector (<c>S</c>) or Texture Browser (<c>T</c>).</summary>
    public void FocusSurfacePanel(bool texturesTab)
    {
        SelectRightDockTab(DockTabSurface);
        if (texturesTab)
            _surfacePanel.ShowTextureBrowser();
        else
            _surfacePanel.ShowSurfaceInspector();
    }

    private void InitDockedPanels()
    {
        _radiantChrome = new EditorRadiantChrome(_commandSink);
        _radiantChrome.HoverExplanationChanged += OnPanelHoverExplanation;
        SetTopChrome(_radiantChrome);

        _rightDockWrapper = new VBoxContainer
        {
            Name = "RadiantRightDock",
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Stop,
        };
        _rightDockWrapper.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 4);

        _rightDockTabs = new EditorSegmentedControl
        {
            Name = "RightDockTabs",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _rightDockTabs.SetItems(new[]
        {
            new EditorSegmentItem(DockTabSurface, "Surface & Textures", EditorIconId.ToolShader, Tooltip: "Surface UV controls and texture gallery (S / T)"),
            new EditorSegmentItem(DockTabEntity, "Entities", EditorIconId.ToolEntity, Tooltip: "Entity list and plain-language inspector (L / N)"),
        });
        _rightDockTabs.Select(DockTabSurface, notify: false);
        _rightDockTabs.SelectionChanged += SelectRightDockTab;
        _rightDockWrapper.AddChild(_rightDockTabs);

        _surfacePanel = new EditorSurfacePanel
        {
            ApplyOpSink = _commitOpSink,
            CommandSink = _commandSink,
            Thumbnails = _thumbnails,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _surfacePanel.HoverExplanationChanged += OnPanelHoverExplanation;
        _surfacePanel.RefusalRaised += OnPanelRefusal;
        _rightDockWrapper.AddChild(_surfacePanel);

        // _entityPanel is constructed lazily on first switch to the Entities tab (EnsureEntityPanel).
        SetRightDock(_rightDockWrapper);

        _radiantStatusBar = new EditorRadiantStatusBar(_commandSink);
        SetStatusStrip(_radiantStatusBar);
    }

    private void SelectRightDockTab(string tabId)
    {
        _activeRightDockTab = string.Equals(tabId, DockTabEntity, StringComparison.Ordinal)
            ? DockTabEntity
            : DockTabSurface;
        _rightDockTabs.Select(_activeRightDockTab, notify: false);
        _surfacePanel.Visible = _activeRightDockTab == DockTabSurface;
        if (_activeRightDockTab == DockTabEntity)
            EnsureEntityPanel().Visible = true;
        else if (_entityPanel is not null)
            _entityPanel.Visible = false;
    }

    private void OnPanelHoverExplanation(string explanation)
    {
        _radiantStatusBar?.SetHoverExplanation(explanation);
    }

    private void OnPanelRefusal(string refusal)
    {
        _radiantStatusBar?.SetRefusal(refusal);
    }

    private void OnEntityListEntrySelected(EditorEntityListEntry entry)
    {
        EditorController? controller = _controllerProvider?.Invoke();
        if (controller is not null)
            controller.SetSelection(new[] { VmapSelection.OfEntity(entry.EntityId) }, $"Select {entry.ClassName}");

        _flyToCallback?.Invoke(entry.FocusTargetPos, entry.WorldPos);
        Layout.CenterAllOn(entry.WorldPos);
    }

    private void ForwardDockedCommitSink(Func<IVmapOp, bool>? sink)
    {
        if (_entityPanel is not null)
            _entityPanel.ApplyOpSink = sink;
        if (_surfacePanel is not null)
            _surfacePanel.ApplyOpSink = sink;
    }

    private void ApplyDockedPanelsScale(float scale)
    {
        _radiantChrome?.ApplyHudScale(scale);
        _entityPanel?.ApplyHudScale(scale);
        _surfacePanel?.ApplyHudScale(scale);
        _radiantStatusBar?.ApplyHudScale(scale);
        if (_rightDockTabs is not null)
            _rightDockTabs.HudScale = scale;
        if (_rightDockWrapper is not null)
            _rightDockWrapper.CustomMinimumSize = new Vector2(EditorHudStyle.Px(EditorSurfacePanel.BaseWidthPx, scale), 0f);
    }

    private void RefreshDockedPanelsChrome()
    {
        _radiantChrome?.RefreshChrome();
        _entityPanel?.RefreshChrome();
        _surfacePanel?.RefreshChrome();
        _radiantStatusBar?.RefreshChrome();
    }

    private void SyncDockedPanels(EditorController? controller, CvarService? cvars)
    {
        VmapDocument? doc = controller?.Document;
        IReadOnlyList<VmapSelection>? selection = controller?.Session?.Selection;
        int geomVer = controller?.GeometryVersion ?? -1;

        EditorTool activeTool = controller?.Tool ?? EditorTool.Select;
        ToolMode activeMode = controller?.Mode ?? ToolMode.Object;
        _radiantChrome.Sync(activeTool, activeMode);

        // Populate material browser catalog lazily ONLY when the user opens the Textures tab so opening
        // Radiant on 75k-brush maps never stalls scanning 450k faces and building 160 hidden thumbnail tiles.
        if (!_materialsPopulated && _surfacePanel.Visible && _surfacePanel.IsTexturesTabActive
            && doc is not null && doc.Brushes.Count > 0)
        {
            var seen = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int b = 0; b < doc.Brushes.Count; b++)
            {
                var faces = doc.Brushes[b].Faces;
                for (int f = 0; f < faces.Count; f++)
                {
                    if (!string.IsNullOrWhiteSpace(faces[f].Material))
                        seen.Add(faces[f].Material);
                }
            }
            if (seen.Count > 0)
                _surfacePanel.SetMaterials(seen);
            _materialsPopulated = true;
        }

        if (_entityPanel is { Visible: true })
        {
            EditorEntityLabelStyle labelStyle = ParseEntityLabelStyle(
                cvars?.GetString(EditorCvarRegistry.CvarEntityLabels));
            _entityPanel.Sync(doc, selection, defs: null, geometryVersion: geomVer, labelStyle: labelStyle);
        }
        if (_surfacePanel.Visible)
            _surfacePanel.Sync(doc, selection, geometryVersion: geomVer, textureLock: controller?.TextureLock ?? true);

        int selCount = selection?.Count ?? 0;
        VmapSelectionKind selKind = selCount > 0 ? selection![0].Kind : VmapSelectionKind.None;
        if (selCount != _lastStatusSelCount || selKind != _lastStatusSelKind)
        {
            _lastStatusSelCount = selCount;
            _lastStatusSelKind = selKind;
            _lastStatusSelSummary = selCount == 0
                ? "No selection"
                : selCount == 1
                    ? $"1 {selKind.ToString().ToLowerInvariant()}"
                    : $"{selCount} items";
        }
        string selSummary = _lastStatusSelSummary;

        RadiantActionStatus lastStatus = Interaction.LastStatus;
        var statusState = new EditorRadiantStatusState
        {
            RefusalReason = lastStatus.IsRefusal ? lastStatus.Message : null,
            HoveredExplanation = !lastStatus.IsRefusal && !string.IsNullOrWhiteSpace(lastStatus.Message)
                ? lastStatus.Message
                : null,
            ActiveTool = activeTool,
            ActiveMode = activeMode,
            IsDragging = Interaction.DragMode != RadiantDragMode.None,
            SelectionCount = selCount,
            SelectionKind = selKind,
            SelectionSummary = selSummary,
            AlignGridSize = Interaction.SnapGridSize,
            GridSnapEnabled = Interaction.GridSnapEnabled,
            EffectivePreset = EditorKeyPreset.NetRadiantClassic,
            HasCustomOverrides = false,
        };
        _radiantStatusBar.Sync(in statusState);
    }

    private static EditorEntityLabelStyle ParseEntityLabelStyle(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return EditorEntityLabelStyle.Both;
        return raw.Trim().ToLowerInvariant() switch
        {
            "plain" => EditorEntityLabelStyle.Plain,
            "technical" => EditorEntityLabelStyle.Technical,
            _ => EditorEntityLabelStyle.Both,
        };
    }
}
