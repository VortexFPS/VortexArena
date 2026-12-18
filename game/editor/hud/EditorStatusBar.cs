using System;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Full-width docked bottom status strip of the map-editor HUD shell (backlog H2, overhaul plan §5, mockup 1).
///
/// Displays live, clickable readouts from left to right:
/// Grid (<c>editor_grid</c>), Align (<c>editor_grid_snap</c>), Geometry snap (<c>cl_editor_snap</c>),
/// selection summary + hovered shader, Quake coordinates or live green drag delta, fly speed, lighting /
/// bake status, next Undo action, and Save state (<c>editor_save</c>).
///
/// Every chip caches its last formatted text, tone, and visibility so per-frame <see cref="Sync"/> calls
/// perform zero Godot label or style updates when state is unchanged.
/// </summary>
public sealed partial class EditorStatusBar : EditorHudPanel
{
    /// <summary>Logical base height in pixels at <c>cl_editor_hud_scale 1</c> (matching <c>.status</c> in <c>mock.css</c>).</summary>
    public const float BaseHeight = 30f;

    private readonly bool _initialized;

    private readonly HBoxContainer _row;
    private readonly EditorHudChip _gridChip;
    private readonly EditorHudChip _alignChip;
    private readonly EditorHudChip _snapChip;
    private readonly VSeparator _div1;
    private readonly EditorHudChip _selectionChip;
    private readonly EditorHudChip _shaderChip;
    private readonly VSeparator _div2;
    private readonly EditorHudChip _coordsChip;
    private readonly EditorHudChip _flyChip;
    private readonly EditorHudChip _lightingChip;
    private readonly EditorHudChip _undoChip;
    private readonly EditorHudChip _saveChip;

    // Change-gated caches (no per-frame layout/string churn)
    private string _cachedGridText = string.Empty;
    private EditorTone _cachedGridTone = EditorTone.Neutral;

    private string _cachedAlignText = string.Empty;
    private EditorTone _cachedAlignTone = EditorTone.Neutral;

    private string _cachedSnapText = string.Empty;
    private EditorTone _cachedSnapTone = EditorTone.Neutral;

    private string _cachedSelectionText = string.Empty;
    private EditorTone _cachedSelectionTone = EditorTone.Neutral;

    private string _cachedShaderText = string.Empty;

    private string _cachedCoordsText = string.Empty;
    private EditorTone _cachedCoordsTone = EditorTone.Neutral;

    private string _cachedFlyText = string.Empty;

    private string _cachedLightingText = string.Empty;
    private EditorTone _cachedLightingTone = EditorTone.Neutral;
    private bool _cachedLightingStale;

    private string _cachedUndoText = string.Empty;

    private string _cachedSaveText = string.Empty;
    private EditorTone _cachedSaveTone = EditorTone.Good;
    private bool _cachedSaveDirty;

    public EditorStatusBar()
    {
        PanelId = "statusbar";
        Name = "EditorStatusBar";
        ClipContents = true;

        AnchorLeft = 0f;
        AnchorRight = 1f;
        AnchorTop = 1f;
        AnchorBottom = 1f;
        OffsetLeft = 0f;
        OffsetRight = 0f;
        OffsetBottom = 0f;
        GrowHorizontal = GrowDirection.Both;
        GrowVertical = GrowDirection.Begin;

        _row = new HBoxContainer
        {
            Name = "StatusBarRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        Body.SizeFlagsVertical = SizeFlags.ExpandFill;
        Body.AddChild(_row);

        // ---- Grid / Align / Geometry Snap ----
        _gridChip = new EditorHudChip(
            text: "Grid 64u off",
            tone: EditorTone.Neutral,
            icon: EditorIconId.ActionGrid,
            onClick: () => RunCommand("editor_grid"),
            filled: false,
            scale: HudScale)
        {
            Name = "GridChip",
            TooltipText = "Drawn world grid — click to toggle (editor_grid)",
        };
        _cachedGridText = "Grid 64u off";
        _row.AddChild(_gridChip);

        _alignChip = new EditorHudChip(
            text: "Align 16u",
            tone: EditorTone.Info,
            icon: EditorIconId.ActionSnap,
            onClick: () => RunCommand("editor_grid_snap"),
            filled: false,
            scale: HudScale)
        {
            Name = "AlignChip",
            TooltipText = "Alignment grid quantization — click to toggle (editor_grid_snap) · hold G + wheel to step",
        };
        _cachedAlignText = "Align 16u";
        _cachedAlignTone = EditorTone.Info;
        _row.AddChild(_alignChip);

        _snapChip = new EditorHudChip(
            text: "Snap 16u",
            tone: EditorTone.Info,
            icon: EditorIconId.ActionSnap,
            onClick: () => RunCommand("editor_snap"),
            filled: false,
            scale: HudScale)
        {
            Name = "SnapChip",
            TooltipText = "Geometry-to-geometry snapping — click to toggle (cl_editor_snap)",
        };
        _cachedSnapText = "Snap 16u";
        _cachedSnapTone = EditorTone.Info;
        _row.AddChild(_snapChip);

        _div1 = MakeDivider();
        _row.AddChild(_div1);

        // ---- Selection summary + hovered shader ----
        _selectionChip = new EditorHudChip(
            text: "No selection",
            tone: EditorTone.Neutral,
            icon: EditorIconId.ToolBrush,
            onClick: null,
            filled: false,
            scale: HudScale)
        {
            Name = "SelectionChip",
            TooltipText = "Current editor selection",
        };
        _cachedSelectionText = "No selection";
        _row.AddChild(_selectionChip);

        _shaderChip = new EditorHudChip(
            text: string.Empty,
            tone: EditorTone.Info,
            icon: EditorIconId.ToolShader,
            onClick: null,
            filled: false,
            scale: HudScale)
        {
            Name = "ShaderChip",
            TooltipText = "Hovered surface shader",
            Visible = false,
        };
        _row.AddChild(_shaderChip);

        _div2 = MakeDivider();
        _row.AddChild(_div2);

        // ---- Coordinates / Live drag delta ----
        _coordsChip = new EditorHudChip(
            text: string.Empty,
            tone: EditorTone.Neutral,
            icon: null,
            onClick: null,
            filled: false,
            scale: HudScale)
        {
            Name = "CoordsChip",
            TooltipText = "Quake-space coordinates (or live drag delta while dragging)",
            Visible = false,
        };
        _row.AddChild(_coordsChip);

        // ---- Fly speed ----
        _flyChip = new EditorHudChip(
            text: "Fly 1x",
            tone: EditorTone.Neutral,
            icon: null,
            onClick: () => RunCommand("editor_flyspeed +"),
            filled: false,
            scale: HudScale)
        {
            Name = "FlyChip",
            TooltipText = "Editor fly speed — scroll wheel to adjust, click to step up",
        };
        _cachedFlyText = "Fly 1x";
        _row.AddChild(_flyChip);

        // ---- Lighting / bake state ----
        _lightingChip = new EditorHudChip(
            text: "Light: Fullbright",
            tone: EditorTone.Neutral,
            icon: EditorIconId.ToolLight,
            onClick: OnLightingClicked,
            filled: false,
            scale: HudScale)
        {
            Name = "LightingChip",
            TooltipText = "Editor lighting preview — click to toggle (or rebake when stale)",
        };
        _cachedLightingText = "Light: Fullbright";
        _row.AddChild(_lightingChip);

        // Flexible spacer docks Undo + Save cleanly to the right edge.
        var spacer = new Control
        {
            Name = "Spacer",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _row.AddChild(spacer);

        // ---- Next Undo ----
        _undoChip = new EditorHudChip(
            text: string.Empty,
            tone: EditorTone.Neutral,
            icon: EditorIconId.ActionUndo,
            onClick: () => RunCommand("editor_undo"),
            filled: false,
            scale: HudScale)
        {
            Name = "UndoChip",
            TooltipText = "Click or press Ctrl+Z to undo the last edit",
            Visible = false,
        };
        _row.AddChild(_undoChip);

        // ---- Save state ----
        _saveChip = new EditorHudChip(
            text: "Saved",
            tone: EditorTone.Good,
            icon: EditorIconId.ActionSave,
            onClick: () => RunCommand("editor_save"),
            filled: false,
            scale: HudScale)
        {
            Name = "SaveChip",
            TooltipText = "Map save status — click to save .vmap package (editor_save)",
        };
        _cachedSaveText = "Saved";
        _row.AddChild(_saveChip);

        _initialized = true;
        ApplyPanelChrome();
    }

    /// <summary>Console command sink invoked when any status chip is clicked in cursor mode.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>
    /// Update every status chip from <paramref name="snapshot"/>.
    /// Only chips whose formatted text, tone, or visibility actually changed touch Godot Controls.
    /// </summary>
    public void Sync(in EditorStatusSnapshot snapshot)
    {
        // Grid
        string gridText = EditorStatusFormatter.FormatGridStatus(snapshot.GridEnabled, snapshot.GridSize);
        EditorTone gridTone = snapshot.GridEnabled ? EditorTone.Accent : EditorTone.Neutral;
        UpdateChip(_gridChip, gridText, gridTone, filled: false, ref _cachedGridText, ref _cachedGridTone);

        // Align
        string alignText = EditorStatusFormatter.FormatAlignStatus(snapshot.AlignEnabled, snapshot.AlignSize);
        EditorTone alignTone = snapshot.AlignEnabled ? EditorTone.Info : EditorTone.Neutral;
        UpdateChip(_alignChip, alignText, alignTone, filled: false, ref _cachedAlignText, ref _cachedAlignTone);

        // Geometry snap
        string snapText = EditorStatusFormatter.FormatSnapStatus(snapshot.SnapEnabled, snapshot.SnapRadius);
        EditorTone snapTone = snapshot.SnapEnabled ? EditorTone.Info : EditorTone.Neutral;
        UpdateChip(_snapChip, snapText, snapTone, filled: false, ref _cachedSnapText, ref _cachedSnapTone);

        // Selection summary
        string selText = EditorStatusFormatter.FormatSelectionSummary(in snapshot);
        EditorTone selTone = snapshot.SelectionCount > 0 ? EditorTone.Accent : EditorTone.Neutral;
        UpdateChip(_selectionChip, selText, selTone, filled: false, ref _cachedSelectionText, ref _cachedSelectionTone);

        // Hovered shader
        string shaderText = EditorStatusFormatter.FormatShortMaterial(snapshot.HoveredMaterial);
        if (!string.Equals(shaderText, _cachedShaderText, StringComparison.Ordinal))
        {
            _cachedShaderText = shaderText;
            bool showShader = shaderText.Length > 0;
            _shaderChip.Visible = showShader;
            if (showShader)
                _shaderChip.SetText(shaderText);
        }

        // Coordinates or live drag delta (green while dragging)
        EditorFormattedChip coords = EditorStatusFormatter.FormatCoords(in snapshot);
        EditorTone coordsTone = EditorHudPalette.FromStatusTone(coords.Tone);
        bool coordsVisible = coords.Text.Length > 0;
        if (_coordsChip.Visible != coordsVisible)
            _coordsChip.Visible = coordsVisible;
        if (coordsVisible)
        {
            UpdateChip(
                _coordsChip,
                coords.Text,
                coordsTone,
                filled: snapshot.IsDragging,
                ref _cachedCoordsText,
                ref _cachedCoordsTone);
        }
        else if (_cachedCoordsText.Length > 0)
        {
            _cachedCoordsText = string.Empty;
        }

        // Fly speed
        string flyText = EditorStatusFormatter.FormatFlySpeed(snapshot.FlySpeed);
        if (!string.Equals(flyText, _cachedFlyText, StringComparison.Ordinal))
        {
            _cachedFlyText = flyText;
            bool showFly = flyText.Length > 0;
            _flyChip.Visible = showFly;
            if (showFly)
                _flyChip.SetText(flyText);
        }

        // Lighting state
        EditorFormattedChip light = EditorStatusFormatter.FormatLightingStatus(in snapshot);
        EditorTone lightTone = EditorHudPalette.FromStatusTone(light.Tone);
        _cachedLightingStale = snapshot.LightingEnabled && snapshot.LightingBaked && snapshot.ShadowsStale
            && !snapshot.BakeRunning && snapshot.ApplyRemaining <= 0;
        UpdateChip(_lightingChip, light.Text, lightTone, filled: false, ref _cachedLightingText, ref _cachedLightingTone);

        // Undo
        string undoText = EditorStatusFormatter.FormatUndoLabel(snapshot.CanUndo, snapshot.UndoLabel);
        if (!string.Equals(undoText, _cachedUndoText, StringComparison.Ordinal))
        {
            _cachedUndoText = undoText;
            bool showUndo = undoText.Length > 0;
            _undoChip.Visible = showUndo;
            if (showUndo)
                _undoChip.SetText(undoText);
        }

        // Save state
        EditorFormattedChip save = EditorStatusFormatter.FormatSaveState(snapshot.IsDirty);
        EditorTone saveTone = EditorHudPalette.FromStatusTone(save.Tone);
        if (!string.Equals(save.Text, _cachedSaveText, StringComparison.Ordinal)
            || saveTone != _cachedSaveTone
            || snapshot.IsDirty != _cachedSaveDirty)
        {
            _cachedSaveText = save.Text;
            _cachedSaveTone = saveTone;
            _cachedSaveDirty = snapshot.IsDirty;
            _saveChip.SetText(save.Text);
            _saveChip.SetTone(saveTone, filled: snapshot.IsDirty);
        }
    }

    protected override void ApplyPanelChrome()
    {
        if (!_initialized)
            return;

        float s = HudScale;
        int height = EditorHudStyle.Px(BaseHeight, s);
        CustomMinimumSize = new Vector2(0f, height);
        OffsetTop = -height;

        AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeDockedBarBox(topEdge: false, s));
        SetBodyPadding(EditorHudStyle.Px(12, s), EditorHudStyle.Px(2, s));
        Body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);

        _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(10, s));

        int divH = EditorHudStyle.Px(14, s);
        _div1.CustomMinimumSize = new Vector2(1f, divH);
        _div2.CustomMinimumSize = new Vector2(1f, divH);

        // Status bar items are clean borderless inline readouts matching .status .item in mock.css.
        foreach (EditorHudChip chip in new[]
        {
            _gridChip, _alignChip, _snapChip, _selectionChip, _shaderChip,
            _coordsChip, _flyChip, _lightingChip, _undoChip, _saveChip,
        })
        {
            chip.Flat = true;
            chip.HudScale = s;
        }
    }

    private void OnLightingClicked()
    {
        if (_cachedLightingStale)
            RunCommand("editor_rebake");
        else
            RunCommand($"toggle {EditorLighting.CvarEnabled}");
    }

    private void RunCommand(string command)
    {
        if (!string.IsNullOrWhiteSpace(command))
            CommandSink?.Invoke(command);
    }

    private static void UpdateChip(
        EditorHudChip chip,
        string text,
        EditorTone tone,
        bool filled,
        ref string cachedText,
        ref EditorTone cachedTone)
    {
        if (!string.Equals(text, cachedText, StringComparison.Ordinal))
        {
            cachedText = text;
            chip.SetText(text);
        }

        if (tone != cachedTone)
        {
            cachedTone = tone;
            chip.SetTone(tone, filled);
        }
    }

    private static VSeparator MakeDivider() => new()
    {
        MouseFilter = MouseFilterEnum.Ignore,
        CustomMinimumSize = new Vector2(1f, 14f),
        SizeFlagsVertical = SizeFlags.ShrinkCenter,
    };
}
