using System;
using System.Globalization;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Self-explaining bottom status bar for the Radiant workspace (backlog R7).
///
/// Displays one clear, plain-English sentence explaining the hovered menu/toolbar control, active drag,
/// current tool/selection action, or refusal reason, paired with compact right-hand chips for selection
/// summary, alignment grid size, and the active key preset (<c>NetRadiant classic</c>).
/// Change-gated with zero <c>_Process</c> nodes and zero raw string-keyed Godot calls.
/// </summary>
public sealed partial class EditorRadiantStatusBar : EditorHudPanel
{
    public const float BaseHeight = 30f;

    private readonly bool _initialized;
    private readonly HBoxContainer _row;
    private readonly EditorIconRect _messageIcon;
    private readonly Label _messageLabel;
    private readonly VSeparator _divider;
    private readonly EditorHudChip _selectionChip;
    private readonly EditorHudChip _gridChip;
    private readonly EditorHudChip _presetChip;

    private EditorRadiantStatusState _lastBaseState;
    private string _overrideHoverText = string.Empty;
    private string _overrideRefusal = string.Empty;

    private string _cachedMessageText = string.Empty;
    private EditorTone _cachedMessageTone = EditorTone.Neutral;
    private EditorIconId _cachedMessageIcon = EditorIconId.ToolSelect;
    private string _cachedSelectionText = string.Empty;
    private string _cachedGridText = string.Empty;
    private EditorTone _cachedGridTone = EditorTone.Info;
    private string _cachedPresetText = string.Empty;

    public EditorRadiantStatusBar() : this(null)
    {
    }

    public EditorRadiantStatusBar(Action<string>? commandSink)
    {
        CommandSink = commandSink;
        PanelId = "radiant.statusbar";
        Name = "EditorRadiantStatusBar";
        ClipContents = true;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;

        _row = new HBoxContainer
        {
            Name = "RadiantStatusRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        Body.SizeFlagsVertical = SizeFlags.ExpandFill;
        Body.AddChild(_row);

        _messageIcon = new EditorIconRect(EditorIconId.ToolSelect, 14f, EditorHudPalette.DimText)
        {
            Name = "MessageIcon",
        };
        _row.AddChild(_messageIcon);

        _messageLabel = new Label
        {
            Name = "ExplanationLabel",
            Text = EditorRadiantStatusModel.Resolve(new EditorRadiantStatusState()).Text,
            ClipText = true,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _cachedMessageText = _messageLabel.Text;
        _row.AddChild(_messageLabel);

        _divider = new VSeparator
        {
            Name = "StatusDivider",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _row.AddChild(_divider);

        _selectionChip = new EditorHudChip(
            text: "No selection",
            tone: EditorTone.Neutral,
            icon: EditorIconId.ToolBrush,
            onClick: null,
            filled: false,
            scale: HudScale)
        {
            Name = "SelectionChip",
            TooltipText = "Current Radiant selection",
        };
        _cachedSelectionText = "No selection";
        _row.AddChild(_selectionChip);

        _gridChip = new EditorHudChip(
            text: "Grid 16u",
            tone: EditorTone.Info,
            icon: EditorIconId.ActionGrid,
            onClick: () => CommandSink?.Invoke("editor_grid_snap"),
            filled: false,
            scale: HudScale)
        {
            Name = "GridChip",
            TooltipText = "Alignment grid step (keys 1–9 or [ / ]) — click to toggle snapping",
        };
        _cachedGridText = "Grid 16u";
        _row.AddChild(_gridChip);

        _presetChip = new EditorHudChip(
            text: "NetRadiant classic",
            tone: EditorTone.Accent,
            icon: EditorIconId.WorkspaceRadiant,
            onClick: () => CommandSink?.Invoke("editor_settings controls"),
            filled: false,
            scale: HudScale)
        {
            Name = "PresetChip",
            TooltipText = "Active key preset — click to view or customize Radiant shortcuts",
        };
        _cachedPresetText = "NetRadiant classic";
        _row.AddChild(_presetChip);

        _initialized = true;
        ApplyPanelChrome();
    }

    /// <summary>Console command sink invoked by clickable status chips.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Latest plain-English sentence displayed in the status bar.</summary>
    public string CurrentMessage => _cachedMessageText;

    /// <summary>Update the live hover explanation text from <see cref="EditorRadiantChrome"/> or docked panels.</summary>
    public void SetHoverExplanation(string? formattedExplanation)
    {
        string next = formattedExplanation?.Trim() ?? string.Empty;
        if (string.Equals(_overrideHoverText, next, StringComparison.Ordinal))
            return;

        _overrideHoverText = next;
        RefreshMessageOnly();
    }

    /// <summary>Display a plain-English refusal reason (takes top priority until cleared).</summary>
    public void SetRefusal(string? refusalReason)
    {
        string next = refusalReason?.Trim() ?? string.Empty;
        if (string.Equals(_overrideRefusal, next, StringComparison.Ordinal))
            return;

        _overrideRefusal = next;
        RefreshMessageOnly();
    }

    /// <summary>Clear any active refusal banner.</summary>
    public void ClearRefusal() => SetRefusal(string.Empty);

    /// <summary>Synchronize live Radiant workspace state into the status line and chips (change-gated).</summary>
    public void Sync(in EditorRadiantStatusState state)
    {
        _lastBaseState = state;
        RefreshMessageOnly();

        string selText = string.IsNullOrWhiteSpace(state.SelectionSummary) ? "No selection" : state.SelectionSummary;
        if (!string.Equals(selText, _cachedSelectionText, StringComparison.Ordinal))
        {
            _cachedSelectionText = selText;
            _selectionChip.SetText(selText);
            _selectionChip.SetTone(state.SelectionCount > 0 ? EditorTone.Accent : EditorTone.Neutral);
        }

        string gridSizeStr = MathF.Abs(state.AlignGridSize) < 1e-4f
            ? "16"
            : state.AlignGridSize.ToString("0.##", CultureInfo.InvariantCulture);
        string gridText = state.GridSnapEnabled ? $"Grid {gridSizeStr}u" : $"Grid {gridSizeStr}u off";
        EditorTone gridTone = state.GridSnapEnabled ? EditorTone.Info : EditorTone.Neutral;
        if (!string.Equals(gridText, _cachedGridText, StringComparison.Ordinal) || gridTone != _cachedGridTone)
        {
            _cachedGridText = gridText;
            _cachedGridTone = gridTone;
            _gridChip.SetText(gridText);
            _gridChip.SetTone(gridTone);
        }

        string presetText = EditorRadiantStatusModel.FormatPresetChip(state.EffectivePreset, state.HasCustomOverrides);
        if (!string.Equals(presetText, _cachedPresetText, StringComparison.Ordinal))
        {
            _cachedPresetText = presetText;
            _presetChip.SetText(presetText);
        }
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (!_initialized)
            return;

        float s = HudScale;
        AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeDockedBarBox(topEdge: false, s));
        SetBodyPadding(EditorHudStyle.Px(12, s), EditorHudStyle.Px(2, s));
        CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(BaseHeight, s));

        _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(10, s));
        _messageIcon.IconSize = EditorHudStyle.Px(14, s);
        _messageLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
        _divider.CustomMinimumSize = new Vector2(1f, EditorHudStyle.Px(14, s));

        _selectionChip.Flat = true;
        _gridChip.Flat = true;
        _presetChip.Flat = true;
        _selectionChip.HudScale = s;
        _gridChip.HudScale = s;
        _presetChip.HudScale = s;
        ApplyMessageTone(_cachedMessageTone);
    }

    private void RefreshMessageOnly()
    {
        EditorRadiantStatusState effective = _lastBaseState;
        if (_overrideRefusal.Length > 0 && string.IsNullOrWhiteSpace(effective.RefusalReason))
            effective = effective with { RefusalReason = _overrideRefusal };
        if (_overrideHoverText.Length > 0 && string.IsNullOrWhiteSpace(effective.HoveredExplanation))
            effective = effective with { HoveredLabel = null, HoveredExplanation = _overrideHoverText };

        EditorRadiantStatusMessage resolved = EditorRadiantStatusModel.Resolve(in effective);
        EditorTone tone = EditorHudPalette.FromStatusTone(resolved.Tone);

        if (!string.Equals(resolved.Text, _cachedMessageText, StringComparison.Ordinal))
        {
            _cachedMessageText = resolved.Text;
            _messageLabel.Text = resolved.Text;
            _messageLabel.TooltipText = resolved.Text;
        }

        if (resolved.Icon != _cachedMessageIcon)
        {
            _cachedMessageIcon = resolved.Icon;
            _messageIcon.IconId = resolved.Icon;
        }

        if (tone != _cachedMessageTone)
        {
            _cachedMessageTone = tone;
            ApplyMessageTone(tone);
        }
    }

    private void ApplyMessageTone(EditorTone tone)
    {
        Color color = tone switch
        {
            EditorTone.Neutral => EditorHudPalette.Text,
            EditorTone.Info => EditorHudPalette.Info,
            EditorTone.Good => EditorHudPalette.Good,
            EditorTone.Warn => EditorHudPalette.Warn,
            EditorTone.Bad => EditorHudPalette.Bad,
            EditorTone.Accent => EditorHudPalette.Accent,
            _ => EditorHudPalette.Text,
        };
        _messageLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        _messageIcon.IconColor = tone == EditorTone.Neutral ? EditorHudPalette.DimText : color;
    }
}
