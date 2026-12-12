using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Decor;

/// <summary>
/// Step 4 ("Finish &amp; Compare") panel for the Decorate workspace (backlog D15, overhaul plan §11.4, Mockup 10).
///
/// <para>Provides:</para>
/// <list type="bullet">
///   <item>Live before/after compare controls: <b>Hold <c>C</c></b> original preview button, <b><c>V</c> Split Wipe</b>
///     toggle + wipe position slider, and <b>What is solid</b> collision-parity view toggle.</item>
///   <item>Summary stats card (rooms, surfaces, pieces, lights, deterministic SHA-256 hash) and green/amber
///     D14 fairness report checklist.</item>
///   <item>Finalize actions: <c>"Keep live recipe"</c> (default compact <c>.vmap</c> storage),
///     <c>"Bake textures &amp; masks into brushes"</c>, <c>"Make your own style from this one"</c>,
///     <c>"Open Playtest (F9)"</c>, and <c>"Clear decoration"</c>.</item>
/// </list>
/// Zero <c>_Process</c> nodes and zero raw string-keyed Godot calls (<c>XG0001</c> clean).
/// </summary>
public sealed partial class EditorDecorFinishPanel : Control
{
    public const float TopOffsetPx = 102f;
    public const float BottomMarginPx = EditorStatusBar.BaseHeight + 12f;
    public const float SideMarginPx = 10f;
    public const float PanelWidthPx = 360f;

    private readonly EditorHudPanel _panel;
    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _content;

    // Compare controls
    private readonly PanelContainer _compareCard;
    private readonly VBoxContainer _compareCol;
    private readonly Label _compareHeader;
    private readonly EditorHudButton _holdOriginalBtn;
    private readonly HBoxContainer _splitToggleRow;
    private readonly EditorHudButton _splitToggleBtn;
    private readonly EditorHudButton _solidViewBtn;
    private readonly HBoxContainer _splitSliderRow;
    private readonly Label _splitSliderLabel;
    private readonly HSlider _splitSlider;

    // Summary stats & fairness report
    private readonly PanelContainer _summaryCard;
    private readonly VBoxContainer _summaryCol;
    private readonly HBoxContainer _summaryTopRow;
    private readonly Label _styleSummaryLabel;
    private readonly EditorHudChip _fairnessChip;
    private readonly Label _statsLabel;
    private readonly Label _hashLabel;
    private readonly VBoxContainer _checklistBox;
    private readonly List<Control> _checklistNodes = new();

    // Finalize actions
    private readonly Label _actionsHeader;
    private readonly PanelContainer _liveRecipeNotice;
    private readonly Label _liveRecipeLabel;
    private readonly EditorHudButton _bakeMaterialsBtn;
    private readonly EditorHudButton _makeOwnStyleBtn;
    private readonly EditorHudButton _playtestBtn;
    private readonly EditorHudButton _clearDecorBtn;

    private VmapDocument? _document;
    private InterpretedMap? _map;
    private DecorThemePack? _activeTheme;
    private DecorSolution? _solution;
    private DecorWorkspaceState _state = new();

    private float _hudScale = 1f;
    private bool _interactive = true;
    private bool _syncingUi;
    private uint _builtDecorVersion = uint.MaxValue;
    private string _builtSolutionFp = "\0";
    private bool _builtSplitEnabled;
    private bool _builtSolidView;
    private bool _builtHoldOriginal;

    public EditorDecorFinishPanel()
    {
        Name = "EditorDecorFinishPanel";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _panel = new EditorHudPanel
        {
            PanelId = "decor.finish",
            Name = "FinishComparePanel",
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            GrowHorizontal = GrowDirection.Begin,
            GrowVertical = GrowDirection.Both,
        };
        _panel.ConfigureHeader("Finish & Compare", EditorIconId.StatusOk, collapsible: true, closable: false);
        _panel.SetRaised(true);
        AddChild(_panel);

        _scroll = new ScrollContainer
        {
            Name = "FinishScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _panel.Body.AddChild(_scroll);

        _content = new VBoxContainer
        {
            Name = "FinishContent",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _scroll.AddChild(_content);

        // ---- 1. Compare Controls Card ----
        _compareCard = new PanelContainer { Name = "CompareCard", MouseFilter = MouseFilterEnum.Ignore };
        _content.AddChild(_compareCard);

        _compareCol = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _compareCard.AddChild(_compareCol);

        _compareHeader = MakeSectionHeader("BEFORE / AFTER COMPARE", EditorHudPalette.Accent);
        _compareCol.AddChild(_compareHeader);

        _holdOriginalBtn = new EditorHudButton("Hold to show original map", EditorIconId.ActionShowAll, keyHint: "C", compact: false, scale: _hudScale)
        {
            Name = "HoldOriginalButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Press and hold (or hold C anywhere in Decorate) to view the original undecorated geometry",
        };
        _holdOriginalBtn.ButtonDown += () => HoldOriginalChanged?.Invoke(true);
        _holdOriginalBtn.ButtonUp += () => HoldOriginalChanged?.Invoke(false);
        _compareCol.AddChild(_holdOriginalBtn);

        _splitToggleRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _compareCol.AddChild(_splitToggleRow);

        _splitToggleBtn = new EditorHudButton("Split wipe", EditorIconId.ToolClip, keyHint: "V", compact: true, scale: _hudScale)
        {
            Name = "SplitWipeToggle",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Pin a split-screen before/after wipe across the viewport (V)",
        };
        _splitToggleBtn.Pressed += () => SplitCompareToggled?.Invoke(!_state.SplitCompareEnabled);
        _splitToggleRow.AddChild(_splitToggleBtn);

        _solidViewBtn = new EditorHudButton("What is solid", EditorIconId.ToolBrush, compact: true, scale: _hudScale)
        {
            Name = "WhatIsSolidToggle",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Show collision-only parity view verifying decoration never alters solid geometry",
        };
        _solidViewBtn.Pressed += () => SolidViewToggled?.Invoke(!_state.SolidViewEnabled);
        _splitToggleRow.AddChild(_solidViewBtn);

        _splitSliderRow = new HBoxContainer { Visible = false, MouseFilter = MouseFilterEnum.Ignore };
        _compareCol.AddChild(_splitSliderRow);

        _splitSliderLabel = new Label { Text = "Split 50%", MouseFilter = MouseFilterEnum.Ignore };
        _splitSliderRow.AddChild(_splitSliderLabel);

        _splitSlider = new HSlider
        {
            MinValue = 0.05,
            MaxValue = 0.95,
            Step = 0.01,
            Value = 0.50,
            FocusMode = FocusModeEnum.None,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Drag to wipe between original (left) and decorated (right)",
        };
        _splitSlider.ValueChanged += v =>
        {
            float fv = (float)v;
            _splitSliderLabel.Text = string.Create(CultureInfo.InvariantCulture, $"Split {MathF.Round(fv * 100f):0}%");
            if (!_syncingUi)
                SplitPositionChanged?.Invoke(fv);
        };
        _splitSliderRow.AddChild(_splitSlider);

        // ---- 2. Summary Stats & Fairness Report Card ----
        _summaryCard = new PanelContainer { Name = "SummaryCard", MouseFilter = MouseFilterEnum.Ignore };
        _content.AddChild(_summaryCard);

        _summaryCol = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _summaryCard.AddChild(_summaryCol);

        _summaryTopRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _summaryCol.AddChild(_summaryTopRow);

        _styleSummaryLabel = new Label
        {
            Text = "No style active",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _summaryTopRow.AddChild(_styleSummaryLabel);

        _fairnessChip = new EditorHudChip("Fair · 0 issues", EditorTone.Good, EditorIconId.StatusOk, filled: true, scale: _hudScale);
        _summaryTopRow.AddChild(_fairnessChip);

        _statsLabel = new Label
        {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _summaryCol.AddChild(_statsLabel);

        _hashLabel = new Label
        {
            Text = "Hash: —",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _summaryCol.AddChild(_hashLabel);

        _checklistBox = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _summaryCol.AddChild(_checklistBox);

        // ---- 3. Finalize Actions ----
        _actionsHeader = MakeSectionHeader("FINALIZE & PLAY", EditorHudPalette.DimText);
        _content.AddChild(_actionsHeader);

        _liveRecipeNotice = new PanelContainer { Name = "LiveRecipeNotice", MouseFilter = MouseFilterEnum.Ignore };
        _content.AddChild(_liveRecipeNotice);

        _liveRecipeLabel = new Label
        {
            Text = "✓ Keep live recipe (default) — stored compactly in your .vmap so you can re-style anytime with zero bloat.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _liveRecipeNotice.AddChild(_liveRecipeLabel);

        _bakeMaterialsBtn = new EditorHudButton("Bake textures & masks into brushes", EditorIconId.ActionSave, compact: false, scale: _hudScale)
        {
            Name = "BakeMaterialsButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Write solved role materials, overlay layers, and D2 RGBA blend masks directly onto map brush faces (1 undo step)",
        };
        _bakeMaterialsBtn.Pressed += () =>
        {
            if (_document is null || _solution is null)
                return;
            OpSubmitted?.Invoke(DecorWorkspaceModel.BuildBakeMaterialsOp(_document, _solution));
        };
        _content.AddChild(_bakeMaterialsBtn);

        _makeOwnStyleBtn = new EditorHudButton("Make your own style from this one", EditorIconId.ModeCreate, compact: true, scale: _hudScale)
        {
            Name = "FinishStyleEditorButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Open the D21 Style Editor cloned from the active style",
        };
        _makeOwnStyleBtn.Pressed += () => OpenStyleEditorRequested?.Invoke(_activeTheme);
        _content.AddChild(_makeOwnStyleBtn);

        _playtestBtn = new EditorHudButton("Open Playtest", EditorIconId.WorkspacePlay, keyHint: "F9", compact: false, scale: _hudScale)
        {
            Name = "OpenPlaytestButton",
            Role = EditorButtonRole.Primary,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Drop into live gameplay on the decorated map (F9)",
        };
        _playtestBtn.Pressed += () => PlaytestRequested?.Invoke();
        _content.AddChild(_playtestBtn);

        _clearDecorBtn = new EditorHudButton("Clear decoration", EditorIconId.ActionDelete, compact: true, scale: _hudScale)
        {
            Name = "ClearDecorationButton",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Reset the decoration recipe back to plain undecorated geometry (1 undo step)",
        };
        _clearDecorBtn.Pressed += () =>
        {
            if (_document is null)
                return;
            OpSubmitted?.Invoke(DecorWorkspaceModel.BuildResetDecorationOp(_document));
        };
        _content.AddChild(_clearDecorBtn);

        ApplyHudScale(1f);
    }

    // =============================================================================================
    //  Public Events & Properties
    // =============================================================================================

    public event Action<IVmapOp>? OpSubmitted;
    public event Action<bool>? HoldOriginalChanged;
    public event Action<bool>? SplitCompareToggled;
    public event Action<float>? SplitPositionChanged;
    public event Action<bool>? SolidViewToggled;
    public event Action<DecorThemePack?>? OpenStyleEditorRequested;
    public event Action? PlaytestRequested;

    public bool HasTextInputFocus => false;

    public bool ContainsPoint(Vector2 screenPos)
        => Visible && _panel.ContainsPoint(screenPos);

    public void SetInteractive(bool interactive)
    {
        _interactive = interactive;
        _panel.SetInteractive(interactive);
    }

    public void ApplyHudScale(float scale)
    {
        _hudScale = EditorHudStyle.ClampScale(scale);
        _panel.ApplyHudScale(_hudScale);
        ApplyChrome();
    }

    public void RefreshChrome()
    {
        _panel.RefreshChrome();
        ApplyChrome();
    }

    /// <summary>Change-gated sync from <see cref="EditorDecorateWorkspace"/>.</summary>
    public void Sync(
        VmapDocument? doc,
        InterpretedMap? map,
        DecorThemePack? activeTheme,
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
        _activeTheme = activeTheme;
        _solution = solution;
        _state = state;

        uint decorVer = doc?.Decor.DecorVersion ?? 0u;
        string solFp = solution?.SolutionFingerprint ?? string.Empty;

        bool changed = decorVer != _builtDecorVersion
            || !string.Equals(solFp, _builtSolutionFp, StringComparison.Ordinal)
            || _state.SplitCompareEnabled != _builtSplitEnabled
            || _state.SolidViewEnabled != _builtSolidView
            || _state.HoldCompareOriginal != _builtHoldOriginal;

        if (!changed)
            return;

        _syncingUi = true;
        try
        {
            _holdOriginalBtn.IsActive = _state.HoldCompareOriginal;
            _splitToggleBtn.IsActive = _state.SplitCompareEnabled;
            _solidViewBtn.IsActive = _state.SolidViewEnabled;
            _splitSliderRow.Visible = _state.SplitCompareEnabled;
            _splitSlider.Value = _state.SplitCompareX;
            _splitSliderLabel.Text = string.Create(CultureInfo.InvariantCulture, $"Split {MathF.Round(_state.SplitCompareX * 100f):0}%");

            if (_document is not null)
            {
                DecorFinishSummary summary = DecorWorkspaceModel.BuildFinishSummary(_document, _map, _solution, _activeTheme);
                _styleSummaryLabel.Text = $"{summary.ThemeDisplayName} · {summary.VariantDisplayName} (#{summary.Seed})";
                _fairnessChip.SetText(summary.FairnessBadge);
                _fairnessChip.SetTone(summary.FairnessPassed ? EditorTone.Good : EditorTone.Warn, filled: true);
                _fairnessChip.SetIcon(summary.FairnessPassed ? EditorIconId.StatusOk : EditorIconId.StatusWarning);

                _statsLabel.Text = string.Create(
                    CultureInfo.InvariantCulture,
                    $"Rooms: {summary.RoomsCount}  ·  Surfaces: {summary.SurfacesCount}\n" +
                    $"Pieces: {summary.PiecesCount}  ·  Lights: {summary.LightsCount}\n" +
                    $"Painted masks: {summary.PaintedMaskCount}  ·  Stale overrides: {summary.OrphanedOverrideCount}");

                _hashLabel.Text = $"Deterministic hash: {summary.ShortFingerprint}";
                _hashLabel.TooltipText = string.IsNullOrEmpty(summary.SolutionFingerprint)
                    ? "No solved decoration yet"
                    : $"SHA-256: {summary.SolutionFingerprint}";

                RebuildChecklist(summary.Checklist);
            }

            _bakeMaterialsBtn.Disabled = _solution is null || _solution.Surfaces.Count == 0;
            _clearDecorBtn.Disabled = _document is null || _document.Decor.Recipe.IsDefault;
        }
        finally
        {
            _syncingUi = false;
        }

        _builtDecorVersion = decorVer;
        _builtSolutionFp = solFp;
        _builtSplitEnabled = _state.SplitCompareEnabled;
        _builtSolidView = _state.SolidViewEnabled;
        _builtHoldOriginal = _state.HoldCompareOriginal;
        SetInteractive(_interactive);
    }

    private void RebuildChecklist(IReadOnlyList<DecorFinishChecklistItem> items)
    {
        for (int i = 0; i < _checklistNodes.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_checklistNodes[i]))
            {
                _checklistBox.RemoveChild(_checklistNodes[i]);
                _checklistNodes[i].QueueFree();
            }
        }
        _checklistNodes.Clear();

        int keyPx = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, _hudScale);
        for (int i = 0; i < items.Count; i++)
        {
            DecorFinishChecklistItem item = items[i];
            var lbl = new Label
            {
                Text = item.Passed ? $"✓ {item.Label}" : $"! {item.Label}",
                TooltipText = item.Detail,
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                MouseFilter = MouseFilterEnum.Stop,
            };
            lbl.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
            lbl.AddThemeColorOverride(EditorHudStyle.PropFontColor, item.Passed ? EditorHudPalette.Good : EditorHudPalette.Warn);
            _checklistBox.AddChild(lbl);
            _checklistNodes.Add(lbl);
        }
    }

    private void ApplyChrome()
    {
        float s = _hudScale;
        float top = EditorHudStyle.Px(TopOffsetPx, s);
        float bottom = EditorHudStyle.Px(BottomMarginPx, s);
        float margin = EditorHudStyle.Px(SideMarginPx, s);
        float w = EditorHudStyle.Px(PanelWidthPx, s);

        _panel.OffsetRight = -margin;
        _panel.OffsetLeft = -(margin + w);
        _panel.OffsetTop = top;
        _panel.OffsetBottom = -bottom;
        _panel.CustomMinimumSize = new Vector2(w, 0f);

        int sep = EditorHudStyle.Px(6, s);
        _content.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sep);
        _compareCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        _splitToggleRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _splitSliderRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
        _summaryCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(4, s));
        _summaryTopRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        _checklistBox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));

        _compareCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: true, padH: 8f, padV: 6f));
        _summaryCard.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(s, raised: true, padH: 8f, padV: 6f));

        StyleBoxFlat liveBox = EditorHudStyle.MakePanelBox(s, raised: false, padH: 8f, padV: 6f);
        liveBox.BorderColor = EditorHudPalette.Good;
        liveBox.BorderWidthLeft = EditorHudStyle.Px(3, s);
        _liveRecipeNotice.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, liveBox);

        ApplySectionFont(_compareHeader, s);
        ApplySectionFont(_actionsHeader, s);

        int capPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        int keyPx = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s);

        _splitSliderLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _splitSliderLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        _styleSummaryLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, capPx);
        _styleSummaryLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _styleSummaryLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _statsLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, capPx);
        _statsLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
        _hashLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _hashLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
        _liveRecipeLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, keyPx);
        _liveRecipeLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Good);

        _holdOriginalBtn.HudScale = s;
        _splitToggleBtn.HudScale = s;
        _solidViewBtn.HudScale = s;
        _fairnessChip.HudScale = s;
        _bakeMaterialsBtn.HudScale = s;
        _makeOwnStyleBtn.HudScale = s;
        _playtestBtn.HudScale = s;
        _clearDecorBtn.HudScale = s;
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
}
