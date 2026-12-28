using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Horizontal contextual Option Bar docked directly below the top bar (backlog H3, overhaul plan §5, mockup 1).
///
/// Left: active tool icon + plain display name, followed by an <see cref="EditorSegmentedControl"/> populated
/// live from <see cref="EditorTools.ModesFor"/> (hidden when empty, e.g. <see cref="EditorTool.None"/>) and
/// the live cycle-mode keycap badge. Clicking any mode segment executes <c>editor_mode &lt;mode&gt;</c>.
///
/// Right: contextual settings for the active tool (toggles, steppers, channel choices, and action buttons)
/// wired directly to real <c>cl_editor_*</c> cvars and <c>editor_*</c> commands via
/// <see cref="EditorToolOptionsModel"/>.
///
/// Syncs incrementally via <see cref="Sync"/>: mode segments and option widgets rebuild only when
/// <see cref="EditorToolHudSnapshot.ActiveTool"/> changes, and live values update only when changed.
/// </summary>
public sealed partial class EditorOptionBar : EditorHudPanel
{
    public const float TopOffsetPx = 52f;
    public const float BarHeightPx = 38f;

    private readonly Action<string>? _executeCommand;
    private readonly HBoxContainer _row;
    private readonly HBoxContainer _toolHeader;
    private readonly EditorIconRect _toolIcon;
    private readonly Label _toolLabel;
    private readonly EditorSegmentedControl _modeSegments;
    private readonly EditorKeyCap _modeCycleKeyCap;
    private readonly VSeparator _optionsDivider;
    private readonly HBoxContainer _optionsContainer;
    private readonly List<OptionBinding> _optionBindings = new(8);

    private EditorToolHudSnapshot _lastState;
    private bool _hasState;
    private bool _bindsSubscribed;

    public EditorOptionBar() : this(null)
    {
    }

    public EditorOptionBar(Action<string>? executeCommand)
    {
        _executeCommand = executeCommand;
        PanelId = "editor.option_bar";

        AnchorLeft = 0.5f;
        AnchorRight = 0.5f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        GrowHorizontal = GrowDirection.Both;
        GrowVertical = GrowDirection.End;

        _row = new HBoxContainer
        {
            Name = "OptionBarRow",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        Body.AddChild(_row);

        _toolHeader = new HBoxContainer
        {
            Name = "ActiveTool",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _row.AddChild(_toolHeader);

        _toolIcon = new EditorIconRect(EditorIconId.ToolNone, 16f, EditorHudPalette.Accent);
        _toolHeader.AddChild(_toolIcon);

        _toolLabel = new Label
        {
            Name = "ToolName",
            Text = "Look",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _toolHeader.AddChild(_toolLabel);

        _modeSegments = new EditorSegmentedControl
        {
            Name = "ModeSegments",
            Visible = false,
        };
        _modeSegments.SelectionChanged += OnModeSegmentSelected;
        _row.AddChild(_modeSegments);

        _modeCycleKeyCap = new EditorKeyCap
        {
            Name = "ModeCycleKey",
            Visible = false,
            TooltipText = "Cycle active tool mode (editor_mode)",
        };
        _modeCycleKeyCap.SetCommand("editor_mode");
        _row.AddChild(_modeCycleKeyCap);

        _optionsDivider = new VSeparator
        {
            Name = "OptionsDivider",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            Visible = false,
        };
        _row.AddChild(_optionsDivider);

        _optionsContainer = new HBoxContainer
        {
            Name = "ContextualOptions",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        _row.AddChild(_optionsContainer);

        ApplyBarChrome();
    }

    /// <summary>Tool currently reflected in the Option Bar.</summary>
    public EditorTool ActiveTool => _lastState.ActiveTool;

    /// <summary>Mode currently selected in the Option Bar's segmented control.</summary>
    public ToolMode ActiveMode => _lastState.ActiveMode;

    public override void _EnterTree()
    {
        base._EnterTree();
        SetBindSubscription(true);
        RefreshModeCycleBadge();
    }

    public override void _ExitTree()
    {
        SetBindSubscription(false);
        base._ExitTree();
    }

    /// <summary>
    /// Incrementally synchronize the Option Bar against <paramref name="state"/>.
    /// Zero work on steady-state frames when <paramref name="state"/> equals the last applied snapshot.
    /// </summary>
    public void Sync(in EditorToolHudSnapshot state)
    {
        if (_hasState && state == _lastState)
            return;

        bool toolChanged = !_hasState || state.ActiveTool != _lastState.ActiveTool;
        bool modeChanged = !_hasState || state.ActiveMode != _lastState.ActiveMode;

        if (toolChanged)
            RebuildForTool(state.ActiveTool);

        if (toolChanged || modeChanged)
            SyncActiveMode(state.ActiveMode);

        SyncOptionValues(in state, force: toolChanged);

        _lastState = state;
        _hasState = true;
    }

    public override void ApplyHudScale(float scale)
    {
        base.ApplyHudScale(scale);
        ApplyBarChrome();
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        ApplyBarChrome();
    }

    private void RebuildForTool(EditorTool tool)
    {
        EditorToolMeta meta = EditorToolRailModel.GetMeta(tool);
        _toolIcon.IconId = meta.Icon;
        _toolLabel.Text = meta.DisplayName;
        _toolHeader.TooltipText = EditorToolRailModel.FormatRailTooltip(meta, boundKeyLabel: null);

        // Mode segments from EditorTools.ModesFor(tool); hidden cleanly when empty (e.g. EditorTool.None).
        IReadOnlyList<EditorToolModeSegment> modeSegs = EditorToolRailModel.BuildModeSegments(tool);
        if (modeSegs.Count == 0)
        {
            _modeSegments.SetItems(Array.Empty<EditorSegmentItem>());
            _modeSegments.Visible = false;
            _modeCycleKeyCap.Visible = false;
        }
        else
        {
            var items = new EditorSegmentItem[modeSegs.Count];
            for (int i = 0; i < modeSegs.Count; i++)
            {
                EditorToolModeSegment seg = modeSegs[i];
                items[i] = new EditorSegmentItem(
                    Id: seg.Id,
                    Label: seg.Label,
                    Icon: seg.Icon,
                    KeyHint: null,
                    Tooltip: seg.Tooltip);
            }
            _modeSegments.SetItems(items);
            _modeSegments.Visible = true;
            RefreshModeCycleBadge();
        }

        // Contextual tool controls on the right.
        RebuildContextualOptions(tool);

        // Ensure newly spawned controls inherit current cursor-mode interactivity immediately.
        SyncInteractivity();
    }

    private void RebuildContextualOptions(EditorTool tool)
    {
        _optionBindings.Clear();
        while (_optionsContainer.GetChildCount() > 0)
        {
            Node child = _optionsContainer.GetChild(0);
            _optionsContainer.RemoveChild(child);
            child.QueueFree();
        }

        IReadOnlyList<EditorToolOptionDescriptor> descriptors = EditorToolOptionsModel.OptionsFor(tool);
        bool hasOptions = descriptors.Count > 0;
        _optionsDivider.Visible = hasOptions;
        _optionsContainer.Visible = hasOptions;

        for (int i = 0; i < descriptors.Count; i++)
        {
            EditorToolOptionDescriptor desc = descriptors[i];
            switch (desc.Kind)
            {
                case EditorToolOptionKind.Toggle:
                    AddToggleOption(desc);
                    break;
                case EditorToolOptionKind.Stepper:
                    AddStepperOption(desc);
                    break;
                case EditorToolOptionKind.Choice:
                    AddChoiceOption(desc);
                    break;
                case EditorToolOptionKind.Action:
                    AddActionOption(desc);
                    break;
            }
        }

        StyleOptionBindings();
    }

    private void AddToggleOption(EditorToolOptionDescriptor desc)
    {
        var btn = new EditorHudButton(desc.Label, desc.Icon, desc.StaticKeyHint, compact: true, scale: HudScale)
        {
            Name = $"Opt_{desc.Id}",
            TooltipText = desc.Tooltip,
        };
        if (!string.IsNullOrEmpty(desc.BoundCommandForKey))
            btn.SetBoundCommand(desc.BoundCommandForKey);

        string? cmd = desc.Command;
        btn.Pressed += () =>
        {
            if (!string.IsNullOrEmpty(cmd))
                _executeCommand?.Invoke(cmd);
        };

        _optionsContainer.AddChild(btn);
        _optionBindings.Add(OptionBinding.ForToggle(desc, btn));
    }

    private void AddStepperOption(EditorToolOptionDescriptor desc)
    {
        var group = new HBoxContainer
        {
            Name = $"Opt_{desc.Id}",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };

        var caption = new Label
        {
            Text = desc.Label,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        group.AddChild(caption);

        var stepperStrip = new HBoxContainer
        {
            Name = "StepperStrip",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        stepperStrip.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        group.AddChild(stepperStrip);

        var decBtn = new EditorHudButton("-", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "Dec",
            SegmentPosition = EditorSegmentPosition.First,
            TooltipText = desc.Tooltip,
        };
        stepperStrip.AddChild(decBtn);

        var valueWell = new PanelContainer
        {
            Name = "ValueWell",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        var valueLabel = new Label
        {
            Name = "Value",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        valueWell.AddChild(valueLabel);
        stepperStrip.AddChild(valueWell);

        var incBtn = new EditorHudButton("+", icon: null, keyHint: null, compact: true, scale: HudScale)
        {
            Name = "Inc",
            SegmentPosition = EditorSegmentPosition.Last,
            TooltipText = desc.Tooltip,
        };
        stepperStrip.AddChild(incBtn);

        OptionBinding binding = OptionBinding.ForStepper(desc, group, caption, decBtn, valueWell, valueLabel, incBtn);
        decBtn.Pressed += () =>
        {
            string? cmd = EditorToolOptionsModel.BuildStepCommand(desc, binding.NumericValue, -1);
            if (!string.IsNullOrEmpty(cmd))
                _executeCommand?.Invoke(cmd);
        };
        incBtn.Pressed += () =>
        {
            string? cmd = EditorToolOptionsModel.BuildStepCommand(desc, binding.NumericValue, +1);
            if (!string.IsNullOrEmpty(cmd))
                _executeCommand?.Invoke(cmd);
        };

        _optionsContainer.AddChild(group);
        _optionBindings.Add(binding);
    }

    private void AddChoiceOption(EditorToolOptionDescriptor desc)
    {
        var group = new HBoxContainer
        {
            Name = $"Opt_{desc.Id}",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };

        var caption = new Label
        {
            Text = desc.Label,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        group.AddChild(caption);

        var seg = new EditorSegmentedControl
        {
            Name = "Choices",
            HudScale = HudScale,
        };

        if (desc.Choices is { Count: > 0 } choices)
        {
            var items = new EditorSegmentItem[choices.Count];
            for (int i = 0; i < choices.Count; i++)
            {
                items[i] = new EditorSegmentItem(
                    Id: i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Label: choices[i],
                    Icon: null,
                    KeyHint: null,
                    Tooltip: desc.Tooltip);
            }
            seg.SetItems(items);
        }

        seg.SelectionChanged += selectedId =>
        {
            if (int.TryParse(selectedId, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int idx))
            {
                string? cmd = EditorToolOptionsModel.BuildChoiceCommand(desc, idx);
                if (!string.IsNullOrEmpty(cmd))
                    _executeCommand?.Invoke(cmd);
            }
        };

        group.AddChild(seg);
        _optionsContainer.AddChild(group);
        _optionBindings.Add(OptionBinding.ForChoice(desc, group, caption, seg));
    }

    private void AddActionOption(EditorToolOptionDescriptor desc)
    {
        var btn = new EditorHudButton(desc.Label, desc.Icon, desc.StaticKeyHint, compact: true, scale: HudScale)
        {
            Name = $"Opt_{desc.Id}",
            TooltipText = desc.Tooltip,
            IsActive = desc.IsPrimaryAction,
        };

        string? cmd = desc.Command;
        btn.Pressed += () =>
        {
            if (!string.IsNullOrEmpty(cmd))
                _executeCommand?.Invoke(cmd);
        };

        _optionsContainer.AddChild(btn);
        _optionBindings.Add(OptionBinding.ForAction(desc, btn));
    }

    private void SyncActiveMode(ToolMode mode)
    {
        if (!_modeSegments.Visible)
            return;

        _modeSegments.Select(mode.ToString(), notify: false);
    }

    private void SyncOptionValues(in EditorToolHudSnapshot state, bool force)
    {
        for (int i = 0; i < _optionBindings.Count; i++)
        {
            OptionBinding binding = _optionBindings[i];
            switch (binding.Descriptor.Id)
            {
                case EditorToolOptionId.GridSnap:
                    UpdateToggle(binding, state.GridSnapEnabled, force);
                    break;
                case EditorToolOptionId.AlignStep:
                    UpdateStepper(binding, state.AlignStepSize, force);
                    break;
                case EditorToolOptionId.GeometrySnap:
                    UpdateToggle(binding, state.GeometrySnapEnabled, force);
                    break;
                case EditorToolOptionId.TextureLock:
                    UpdateToggle(binding, state.TextureLockEnabled, force);
                    break;
                case EditorToolOptionId.EntityOcclusion:
                    UpdateToggle(binding, state.EntityOcclusionEnabled, force);
                    break;
                case EditorToolOptionId.PaintChannel:
                    UpdateChoice(binding, Math.Clamp(state.PaintChannel, 0, 3), force);
                    break;
                case EditorToolOptionId.PaintRadius:
                    UpdateStepper(binding, state.PaintRadius, force);
                    break;
                case EditorToolOptionId.PaintStrength:
                    UpdateStepper(binding, state.PaintStrength, force);
                    break;
                case EditorToolOptionId.PaintHardness:
                    UpdateStepper(binding, state.PaintHardness, force);
                    break;
                case EditorToolOptionId.LightingPreview:
                    UpdateToggle(binding, state.LightingPreviewEnabled, force);
                    break;
                case EditorToolOptionId.WaypointShowLinks:
                    UpdateToggle(binding, state.WaypointShowLinks, force);
                    break;
                case EditorToolOptionId.ClipKeep:
                {
                    string keepLabel = EditorToolOptionsModel.FormatClipKeepLabel(state.ClipKeep);
                    if (force || !string.Equals(binding.TextCache, keepLabel, StringComparison.Ordinal))
                    {
                        binding.TextCache = keepLabel;
                        binding.Button?.SetLabel(keepLabel);
                    }
                    break;
                }
                case EditorToolOptionId.ClipApply:
                {
                    bool ready = state.ClipPointCount >= state.ClipPointsNeeded;
                    if (force || binding.BoolValue != ready)
                    {
                        binding.BoolValue = ready;
                        if (binding.Button is { } btn)
                        {
                            btn.Disabled = !ready;
                            btn.IsActive = ready;
                        }
                    }
                    break;
                }
                case EditorToolOptionId.ClipClear:
                {
                    bool hasPoints = state.ClipPointCount > 0;
                    if (force || binding.BoolValue != hasPoints)
                    {
                        binding.BoolValue = hasPoints;
                        if (binding.Button is { } btn)
                            btn.Disabled = !hasPoints;
                    }
                    break;
                }
                case EditorToolOptionId.MeasureClear:
                {
                    bool hasPoints = state.MeasurePointCount > 0;
                    if (force || binding.BoolValue != hasPoints)
                    {
                        binding.BoolValue = hasPoints;
                        if (binding.Button is { } btn)
                            btn.Disabled = !hasPoints;
                    }
                    break;
                }
            }
        }
    }

    private static void UpdateToggle(OptionBinding binding, bool enabled, bool force)
    {
        if (!force && binding.BoolValue == enabled)
            return;

        binding.BoolValue = enabled;
        if (binding.Button is { } btn)
            btn.IsActive = enabled;
    }

    private static void UpdateStepper(OptionBinding binding, float value, bool force)
    {
        if (!force && MathF.Abs(binding.NumericValue - value) < 0.0005f)
            return;

        binding.NumericValue = value;
        string formatted = EditorToolOptionsModel.FormatValue(binding.Descriptor, value);
        if (force || !string.Equals(binding.TextCache, formatted, StringComparison.Ordinal))
        {
            binding.TextCache = formatted;
            if (binding.ValueLabel is { } lbl)
                lbl.Text = formatted;
        }
    }

    private static void UpdateChoice(OptionBinding binding, int index, bool force)
    {
        if (!force && binding.IntValue == index)
            return;

        binding.IntValue = index;
        binding.ChoiceControl?.Select(
            index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            notify: false);
    }

    private void OnModeSegmentSelected(string segmentId)
    {
        if (EditorToolRailModel.TryParseModeCommand(segmentId, out ToolMode mode))
            _executeCommand?.Invoke(EditorToolRailModel.CommandForMode(mode));
    }

    private void ApplyBarChrome()
    {
        if (_row is null)
            return;

        float s = HudScale;

        int top = EditorHudStyle.Px(TopOffsetPx, s);
        int minH = EditorHudStyle.Px(BarHeightPx, s);
        OffsetTop = top;
        OffsetBottom = top;
        OffsetLeft = 0f;
        OffsetRight = 0f;
        CustomMinimumSize = new Vector2(0f, minH);

        if (Body.GetParent() is MarginContainer bodyMargin)
        {
            int padH = EditorHudStyle.Px(8, s);
            int padV = EditorHudStyle.Px(3, s);
            bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, padH);
            bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, padH);
            bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, padV);
            bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, padV);
        }

        Body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        _toolHeader.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));

        _toolIcon.IconSize = EditorHudStyle.Px(15, s);
        _toolLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s));
        _toolLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            _toolLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

        _modeSegments.HudScale = s;
        _modeCycleKeyCap.HudScale = MathF.Max(EditorHudStyle.MinScale, s * 0.88f);
        _optionsDivider.CustomMinimumSize = new Vector2(1f, EditorHudStyle.Px(18, s));
        _optionsContainer.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));

        StyleOptionBindings();
    }

    private void StyleOptionBindings()
    {
        if (_optionBindings is null)
            return;

        float s = HudScale;
        int captionPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
        int tightGap = EditorHudStyle.Px(3, s);
        int stepBtnW = EditorHudStyle.Px(20, s);
        int wellMinW = EditorHudStyle.Px(38, s);

        for (int i = 0; i < _optionBindings.Count; i++)
        {
            OptionBinding binding = _optionBindings[i];

            if (binding.Button is { } btn)
                btn.HudScale = s;

            if (binding.Group is { } grp)
                grp.AddThemeConstantOverride(EditorHudStyle.PropSeparation, tightGap);

            if (binding.Caption is { } cap)
            {
                cap.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
                cap.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            }

            if (binding.DecButton is { } dec)
            {
                dec.HudScale = s;
                dec.CustomMinimumSize = new Vector2(stepBtnW, 0f);
            }

            if (binding.IncButton is { } inc)
            {
                inc.HudScale = s;
                inc.CustomMinimumSize = new Vector2(stepBtnW, 0f);
            }

            if (binding.ValueWell is { } well)
            {
                StyleBoxFlat wellBox = EditorHudStyle.MakeSegmentBox(
                    EditorButtonVisualState.Normal, EditorSegmentPosition.Middle, s, padH: 6f, padV: 2f);
                wellBox.BgColor = EditorHudPalette.Well;
                well.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, wellBox);
                well.CustomMinimumSize = new Vector2(wellMinW, 0f);
            }

            if (binding.ValueLabel is { } val)
            {
                val.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, captionPx);
                val.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
                if (EditorHudStyle.MonoFont is { } mono)
                    val.AddThemeFontOverride(EditorHudStyle.PropFont, mono);
            }

            if (binding.ChoiceControl is { } choice)
                choice.HudScale = s;
        }
    }

    private void RefreshModeCycleBadge()
    {
        if (_modeCycleKeyCap is null)
            return;

        _modeCycleKeyCap.RefreshBind();
        _modeCycleKeyCap.Visible = _modeSegments.Visible && !_modeCycleKeyCap.IsUnbound;
    }

    private void SetBindSubscription(bool subscribe)
    {
        if (subscribe == _bindsSubscribed)
            return;

        if (subscribe)
            EditorBinds.Changed += OnBindsChanged;
        else
            EditorBinds.Changed -= OnBindsChanged;

        _bindsSubscribed = subscribe;
    }

    private void OnBindsChanged() => RefreshModeCycleBadge();

    private sealed class OptionBinding
    {
        public EditorToolOptionDescriptor Descriptor { get; }
        public EditorHudButton? Button { get; }
        public HBoxContainer? Group { get; }
        public Label? Caption { get; }
        public EditorHudButton? DecButton { get; }
        public PanelContainer? ValueWell { get; }
        public Label? ValueLabel { get; }
        public EditorHudButton? IncButton { get; }
        public EditorSegmentedControl? ChoiceControl { get; }

        public bool BoolValue { get; set; }
        public float NumericValue { get; set; }
        public int IntValue { get; set; } = -1;
        public string TextCache { get; set; } = string.Empty;

        private OptionBinding(
            EditorToolOptionDescriptor descriptor,
            EditorHudButton? button = null,
            HBoxContainer? group = null,
            Label? caption = null,
            EditorHudButton? decButton = null,
            PanelContainer? valueWell = null,
            Label? valueLabel = null,
            EditorHudButton? incButton = null,
            EditorSegmentedControl? choiceControl = null)
        {
            Descriptor = descriptor;
            Button = button;
            Group = group;
            Caption = caption;
            DecButton = decButton;
            ValueWell = valueWell;
            ValueLabel = valueLabel;
            IncButton = incButton;
            ChoiceControl = choiceControl;
            NumericValue = descriptor.DefaultValue;
        }

        public static OptionBinding ForToggle(EditorToolOptionDescriptor desc, EditorHudButton btn)
            => new(desc, button: btn);

        public static OptionBinding ForAction(EditorToolOptionDescriptor desc, EditorHudButton btn)
            => new(desc, button: btn);

        public static OptionBinding ForStepper(
            EditorToolOptionDescriptor desc,
            HBoxContainer group,
            Label caption,
            EditorHudButton decBtn,
            PanelContainer well,
            Label valueLabel,
            EditorHudButton incBtn)
            => new(desc, group: group, caption: caption, decButton: decBtn, valueWell: well, valueLabel: valueLabel, incButton: incBtn);

        public static OptionBinding ForChoice(
            EditorToolOptionDescriptor desc,
            HBoxContainer group,
            Label caption,
            EditorSegmentedControl seg)
            => new(desc, group: group, caption: caption, choiceControl: seg);
    }
}
