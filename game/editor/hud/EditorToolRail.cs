using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Vertical left-docked tool rail (backlog H3, overhaul plan §5, mockup 1).
///
/// Renders one compact <see cref="EditorHudButton"/> per <see cref="EditorTool"/> in
/// <see cref="EditorToolRailModel.All"/> order, with a thin divider between the six primary tools
/// (<see cref="EditorTool.Select"/>..<see cref="EditorTool.Patch"/>) and the remaining tools
/// (<see cref="EditorTool.Shader"/>..<see cref="EditorTool.Measure"/> plus <see cref="EditorTool.None"/>).
/// Bound tools carry a live corner <see cref="EditorKeyCap"/> badge synced with <see cref="EditorBinds"/>.
///
/// Hosts a companion dismissible 1-line description callout card (<see cref="DescriptionPanel"/>) positioned
/// beside the active tool button, controlled by <see cref="EditorHudShell.CvarRailDesc"/>.
/// </summary>
public sealed partial class EditorToolRail : EditorHudPanel
{
    public const float RailLeftPx = 10f;
    public const float RailTopPx = 104f;
    public const float RailPadPx = 5f;
    public const float ButtonWidthPx = 40f;
    public const float ButtonHeightPx = 38f;
    public const float ButtonGapPx = 2f;
    public const float DividerHeightPx = 7f;
    public const float CalloutGapPx = 10f;

    private readonly Action<string>? _executeCommand;
    private readonly List<RailEntry> _entries = new(14);
    private readonly Dictionary<EditorTool, RailEntry> _entryByTool = new(14);
    private readonly MarginContainer _dividerWrap;
    private readonly ToolDescriptionCallout _descriptionPanel;

    private EditorTool _activeTool = EditorTool.None;
    private bool _showDescription = true;
    private bool _hasSynced;
    private bool _bindsSubscribed;

    public EditorToolRail() : this(null)
    {
    }

    public EditorToolRail(Action<string>? executeCommand)
    {
        _executeCommand = executeCommand;
        PanelId = "editor.tool_rail";

        AnchorLeft = 0f;
        AnchorRight = 0f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        GrowHorizontal = GrowDirection.End;
        GrowVertical = GrowDirection.End;

        _dividerWrap = new MarginContainer
        {
            Name = "PrimaryDivider",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        var divider = new HSeparator { MouseFilter = MouseFilterEnum.Ignore };
        _dividerWrap.AddChild(divider);

        _descriptionPanel = new ToolDescriptionCallout(OnDismissDescription)
        {
            Name = "EditorToolDescriptionCallout",
            PanelId = "editor.tool_rail_desc",
            Visible = false,
        };

        BuildButtons();
        ApplyRailChrome();
        RefreshBinds();
        Resized += PositionDescriptionCallout;
    }

    /// <summary>
    /// Companion dismissible 1-line description card shown beside the active tool button.
    /// Registered separately with <see cref="EditorHudShell.AddPanel"/> so its hit-test rect,
    /// cursor-mode interactivity, and HUD scale stay in lockstep with the rail.
    /// </summary>
    public EditorHudPanel DescriptionPanel => _descriptionPanel;

    /// <summary>Currently highlighted tool on the rail.</summary>
    public EditorTool ActiveTool => _activeTool;

    public override void _EnterTree()
    {
        base._EnterTree();
        SetBindSubscription(true);
        RefreshBinds();
    }

    public override void _ExitTree()
    {
        SetBindSubscription(false);
        base._ExitTree();
    }

    /// <summary>
    /// Incrementally sync the active tool highlight and description callout visibility.
    /// Zero work when neither value has changed.
    /// </summary>
    public void Sync(EditorTool activeTool, bool showDescription)
    {
        bool toolChanged = !_hasSynced || _activeTool != activeTool;
        bool descChanged = !_hasSynced || _showDescription != showDescription;

        if (!toolChanged && !descChanged)
            return;

        if (toolChanged)
        {
            if (_hasSynced && _entryByTool.TryGetValue(_activeTool, out RailEntry prev))
            {
                prev.Button.IsActive = false;
                prev.KeyBadge.Accent = false;
            }

            _activeTool = activeTool;

            if (_entryByTool.TryGetValue(_activeTool, out RailEntry next))
            {
                next.Button.IsActive = true;
                next.KeyBadge.Accent = true;
            }

            EditorToolMeta meta = EditorToolRailModel.GetMeta(_activeTool);
            _descriptionPanel.SetTool(meta);
        }

        _showDescription = showDescription;
        _hasSynced = true;

        _descriptionPanel.Visible = _showDescription;
        if (_showDescription)
            PositionDescriptionCallout();
    }

    public override void ApplyHudScale(float scale)
    {
        base.ApplyHudScale(scale);
        ApplyRailChrome();
        PositionDescriptionCallout();
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        ApplyRailChrome();
    }

    private void BuildButtons()
    {
        IReadOnlyList<EditorToolMeta> tools = EditorToolRailModel.All;
        bool dividerAdded = false;

        for (int i = 0; i < tools.Count; i++)
        {
            EditorToolMeta meta = tools[i];
            if (!meta.IsPrimary && !dividerAdded)
            {
                Body.AddChild(_dividerWrap);
                dividerAdded = true;
            }

            var btn = new EditorHudButton(label: null, icon: meta.Icon, keyHint: null, compact: true, scale: HudScale)
            {
                Name = $"Tool_{meta.TechnicalName}",
                Role = EditorButtonRole.Flat,
                IsActive = meta.Tool == _activeTool,
            };

            // Corner keycap badge (.kbd.sm) anchored bottom-right without covering the tool icon.
            var badge = new EditorKeyCap
            {
                Name = "KeyBadge",
                Compact = true,
                Accent = meta.Tool == _activeTool,
                MouseFilter = MouseFilterEnum.Ignore,
                Visible = false,
            };
            badge.SetAnchorsPreset(LayoutPreset.BottomRight);
            badge.GrowHorizontal = GrowDirection.Begin;
            badge.GrowVertical = GrowDirection.Begin;
            badge.OffsetRight = 2f;
            badge.OffsetBottom = 2f;
            badge.SetCommand(meta.Command);
            btn.AddChild(badge);

            string cmd = meta.Command;
            btn.Pressed += () => _executeCommand?.Invoke(cmd);

            Body.AddChild(btn);

            var entry = new RailEntry(meta, i, btn, badge);
            _entries.Add(entry);
            _entryByTool[meta.Tool] = entry;
        }
    }

    private void ApplyRailChrome()
    {
        // Constructor runs base.ApplyPanelChrome() before _entries is populated; guard safely.
        if (_entries is null)
            return;

        float s = HudScale;

        OffsetLeft = EditorHudStyle.Px(RailLeftPx, s);
        OffsetTop = EditorHudStyle.Px(RailTopPx, s);
        OffsetRight = OffsetLeft;
        OffsetBottom = OffsetTop;

        if (Body.GetParent() is MarginContainer bodyMargin)
        {
            int pad = EditorHudStyle.Px(RailPadPx, s);
            bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, pad);
            bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, pad);
            bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, pad);
            bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, pad);
        }

        Body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(ButtonGapPx, s));

        if (_dividerWrap is not null)
        {
            int vPad = EditorHudStyle.Px(3, s);
            int hPad = EditorHudStyle.Px(4, s);
            _dividerWrap.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, vPad);
            _dividerWrap.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, vPad);
            _dividerWrap.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, hPad);
            _dividerWrap.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, hPad);
        }

        int btnW = EditorHudStyle.Px(ButtonWidthPx, s);
        int btnH = EditorHudStyle.Px(ButtonHeightPx, s);

        for (int i = 0; i < _entries.Count; i++)
        {
            RailEntry entry = _entries[i];
            entry.Button.HudScale = s;
            entry.Button.CustomMinimumSize = new Vector2(btnW, btnH);
            entry.KeyBadge.Compact = true;
            entry.KeyBadge.HudScale = s;
        }
    }

    private void PositionDescriptionCallout()
    {
        if (_descriptionPanel is null || !_entryByTool.TryGetValue(_activeTool, out RailEntry active))
            return;

        float s = HudScale;
        float railWidth = Size.X > 1f
            ? Size.X
            : EditorHudStyle.Px(ButtonWidthPx + RailPadPx * 2f + 2f, s);

        float left = EditorHudStyle.Px(RailLeftPx, s) + railWidth + EditorHudStyle.Px(CalloutGapPx, s);

        // Prefer live global Y after Godot has laid out the rail, falling back to exact deterministic slot math on frame 0.
        float btnTop;
        if (active.Button.Size.Y > 1f && IsInsideTree())
        {
            btnTop = active.Button.GlobalPosition.Y;
        }
        else
        {
            int btnH = EditorHudStyle.Px(ButtonHeightPx, s);
            int gap = EditorHudStyle.Px(ButtonGapPx, s);
            int pad = EditorHudStyle.Px(RailPadPx, s);
            int divExtra = active.Meta.IsPrimary ? 0 : EditorHudStyle.Px(DividerHeightPx, s) + gap;
            btnTop = EditorHudStyle.Px(RailTopPx, s) + 1f + pad + active.Index * (btnH + gap) + divExtra;
        }

        _descriptionPanel.AnchorLeft = 0f;
        _descriptionPanel.AnchorRight = 0f;
        _descriptionPanel.AnchorTop = 0f;
        _descriptionPanel.AnchorBottom = 0f;
        _descriptionPanel.GrowHorizontal = GrowDirection.End;
        _descriptionPanel.GrowVertical = GrowDirection.End;
        _descriptionPanel.OffsetLeft = left;
        _descriptionPanel.OffsetTop = btnTop + EditorHudStyle.Px(2, s);
        _descriptionPanel.OffsetRight = left;
        _descriptionPanel.OffsetBottom = _descriptionPanel.OffsetTop;
    }

    private void RefreshBinds()
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            RailEntry entry = _entries[i];
            entry.KeyBadge.RefreshBind();
            bool bound = !entry.KeyBadge.IsUnbound;
            entry.KeyBadge.Visible = bound;
            entry.Button.TooltipText = EditorToolRailModel.FormatRailTooltip(
                entry.Meta,
                bound ? entry.KeyBadge.KeyText : null);
        }
    }

    private void OnDismissDescription()
    {
        _showDescription = false;
        _descriptionPanel.Visible = false;
        _executeCommand?.Invoke($"{EditorHudShell.CvarRailDesc} 0");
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

    private void OnBindsChanged() => RefreshBinds();

    private readonly record struct RailEntry(
        EditorToolMeta Meta,
        int Index,
        EditorHudButton Button,
        EditorKeyCap KeyBadge);

    /// <summary>
    /// Compact 1-line active-tool callout card positioned beside the active tool button on the rail.
    /// Dismissible via a tiny <c>×</c> button that persists <c>cl_editor_rail_desc 0</c>.
    /// </summary>
    private sealed partial class ToolDescriptionCallout : EditorHudPanel
    {
        private readonly HBoxContainer _row;
        private readonly Label _nameLabel;
        private readonly Label _dashLabel;
        private readonly Label _descLabel;
        private readonly Button _dismissBtn;
        private readonly EditorIconRect _dismissIcon;

        public ToolDescriptionCallout() : this(null)
        {
        }

        public ToolDescriptionCallout(Action? onDismiss)
        {
            SetRaised(true);

            _row = new HBoxContainer
            {
                Name = "CalloutRow",
                MouseFilter = MouseFilterEnum.Ignore,
            };
            Body.AddChild(_row);

            _nameLabel = new Label
            {
                Name = "ToolName",
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _row.AddChild(_nameLabel);

            _dashLabel = new Label
            {
                Name = "Dash",
                Text = "—",
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _row.AddChild(_dashLabel);

            _descLabel = new Label
            {
                Name = "Description",
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            _row.AddChild(_descLabel);

            _dismissIcon = new EditorIconRect(EditorIconId.Close, 11f, EditorHudPalette.DimText);
            _dismissBtn = new Button
            {
                Name = "Dismiss",
                Text = string.Empty,
                Flat = true,
                FocusMode = FocusModeEnum.None,
                MouseDefaultCursorShape = CursorShape.PointingHand,
                TooltipText = $"Hide tool descriptions ({EditorHudShell.CvarRailDesc} 0)",
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };
            var iconCenter = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
            iconCenter.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            iconCenter.AddChild(_dismissIcon);
            _dismissBtn.AddChild(iconCenter);
            _dismissBtn.Pressed += () => onDismiss?.Invoke();
            _row.AddChild(_dismissBtn);

            ApplyCalloutChrome();
        }

        public void SetTool(EditorToolMeta meta)
        {
            _nameLabel.Text = meta.DisplayName;
            _descLabel.Text = meta.Description;
        }

        protected override void ApplyPanelChrome()
        {
            base.ApplyPanelChrome();
            ApplyCalloutChrome();
        }

        private void ApplyCalloutChrome()
        {
            if (_row is null)
                return;

            float s = HudScale;

            // Accent-tinted hairline border matching Mockup 1's active tool description card.
            StyleBoxFlat box = EditorHudStyle.MakePanelBox(s, raised: true, padH: 0f, padV: 0f);
            box.BorderColor = EditorHudPalette.AccentBorder;
            AddThemeStyleboxOverride(EditorHudStyle.PropPanel, box);

            if (Body.GetParent() is MarginContainer bodyMargin)
            {
                int padH = EditorHudStyle.Px(9, s);
                int padV = EditorHudStyle.Px(4, s);
                bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, padH);
                bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, EditorHudStyle.Px(5, s));
                bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, padV);
                bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, padV);
            }

            _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));

            int fontPx = EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s);
            _nameLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
            _nameLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
            if (EditorHudStyle.BoldFont is { } bold)
                _nameLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

            _dashLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
            _dashLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);

            _descLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, fontPx);
            _descLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);

            int btnSize = EditorHudStyle.Px(18, s);
            _dismissBtn.CustomMinimumSize = new Vector2(btnSize, btnSize);
            _dismissIcon.IconSize = EditorHudStyle.Px(10, s);
        }
    }
}
