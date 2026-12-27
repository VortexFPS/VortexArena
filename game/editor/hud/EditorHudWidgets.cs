using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>Visual role of an <see cref="EditorHudButton"/> matching <c>mock.css</c> button variants.</summary>
public enum EditorButtonRole
{
    Default,
    Primary,
    Blue,
    Ghost,
    Flat,
    TopTab,
    UnderlineTab,
}

/// <summary>
/// Reusable Control-based base panel for all map-editor HUD surfaces (backlog H1, foundation for H2–H10).
///
/// Matches <c>.panel</c> in <c>mock.css</c>: dark translucent slate-navy frame (<c>rgb(9 14 24 / .86)</c>),
/// crisp 1px steel-blue hairline border, 4px corner radius, clean uppercase <c>h3</c> header bar, and
/// pass-through cursor-mode interactivity switching.
/// </summary>
public partial class EditorHudPanel : PanelContainer
{
    private readonly VBoxContainer _outer;
    private readonly PanelContainer _headerBar;
    private readonly HBoxContainer _headerRow;
    private readonly EditorIconRect _headerIcon;
    private readonly Label _headerTitle;
    private readonly Label _headerMeta;
    private readonly Button _collapseButton;
    private readonly EditorIconRect _collapseIcon;
    private readonly Button _closeButton;
    private readonly MarginContainer _bodyMargin;

    private readonly Dictionary<Control, MouseFilterEnum> _savedFilters = new();
    private float _hudScale = 1f;
    private bool _hasHeader;
    private bool _collapsible;
    private bool _closable;
    private bool _raised;
    private Action? _onClose;

    public EditorHudPanel()
    {
        _outer = new VBoxContainer
        {
            Name = "Outer",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _outer.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        AddChild(_outer);

        // Optional header bar (hidden until ConfigureHeader is called).
        _headerBar = new PanelContainer { Name = "Header", Visible = false, MouseFilter = MouseFilterEnum.Ignore };
        _outer.AddChild(_headerBar);

        _headerRow = new HBoxContainer { Name = "HeaderRow", MouseFilter = MouseFilterEnum.Ignore };
        _headerBar.AddChild(_headerRow);

        _headerIcon = new EditorIconRect(EditorIconId.ToolNone, 13f, EditorHudPalette.DimText) { Visible = false };
        _headerRow.AddChild(_headerIcon);

        _headerTitle = new Label
        {
            Name = "Title",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _headerRow.AddChild(_headerTitle);

        _headerMeta = new Label
        {
            Name = "HeaderMeta",
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        _headerRow.AddChild(_headerMeta);

        _collapseIcon = new EditorIconRect(EditorIconId.ChevronDown, 12f, EditorHudPalette.DimText);
        _collapseButton = MakeHeaderIconButton("Collapse", _collapseIcon, () => SetCollapsed(!IsCollapsed));
        _collapseButton.Visible = false;
        _headerRow.AddChild(_collapseButton);

        var closeIcon = new EditorIconRect(EditorIconId.Close, 12f, EditorHudPalette.DimText);
        _closeButton = MakeHeaderIconButton("Close", closeIcon, () => _onClose?.Invoke());
        _closeButton.Visible = false;
        _headerRow.AddChild(_closeButton);

        // Body content container
        _bodyMargin = new MarginContainer
        {
            Name = "BodyMargin",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _outer.AddChild(_bodyMargin);

        Body = new VBoxContainer
        {
            Name = "Body",
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _bodyMargin.AddChild(Body);

        ApplyPanelChrome();
    }

    /// <summary>Stable identifier for diagnostics and future layout persistence.</summary>
    public string PanelId { get; set; } = string.Empty;

    /// <summary>Primary vertical container where subclasses place their controls.</summary>
    public VBoxContainer Body { get; }

    /// <summary>True when the panel's body is folded beneath its header bar.</summary>
    public bool IsCollapsed { get; private set; }

    /// <summary>True while the panel and its controls accept mouse clicks and hover.</summary>
    public bool IsInteractive { get; private set; } = true;

    /// <summary>Current scale applied to this panel.</summary>
    public float HudScale => _hudScale;

    /// <summary>Raised whenever <see cref="SetCollapsed"/> toggles the collapsed state.</summary>
    public event Action<bool>? CollapsedChanged;

    /// <summary>Configure (or update) the panel's optional <c>h3</c> header bar.</summary>
    public void ConfigureHeader(
        string title,
        EditorIconId? icon = null,
        bool collapsible = false,
        bool closable = false,
        Action? onClose = null)
    {
        _hasHeader = true;
        _collapsible = collapsible;
        _closable = closable;
        _onClose = onClose;

        _headerBar.Visible = true;
        _headerTitle.Text = title.ToUpperInvariant();

        if (icon.HasValue)
        {
            _headerIcon.IconId = icon.Value;
            _headerIcon.Visible = true;
        }
        else
        {
            _headerIcon.Visible = false;
        }

        _collapseButton.Visible = _collapsible;
        _closeButton.Visible = _closable;
        ApplyPanelChrome();
        SyncInteractivity();
    }

    /// <summary>Update the header title text without rebuilding controls.</summary>
    public void SetHeaderTitle(string title) => _headerTitle.Text = title.ToUpperInvariant();

    /// <summary>Show a dim right-aligned subtitle in the header bar (e.g. <c>"18 installed"</c>, <c>"1 brush"</c>).</summary>
    public void SetHeaderMeta(string? meta)
    {
        string text = meta ?? string.Empty;
        _headerMeta.Text = text;
        _headerMeta.Visible = text.Length > 0;
    }

    /// <summary>Use elevated styling (stronger border and drop shadow) for popovers or floating panels.</summary>
    public void SetRaised(bool raised)
    {
        if (_raised == raised) return;
        _raised = raised;
        ApplyPanelChrome();
    }

    /// <summary>Collapse or expand the panel's <see cref="Body"/> beneath its header bar.</summary>
    public void SetCollapsed(bool collapsed)
    {
        if (!_hasHeader)
            return;
        if (IsCollapsed == collapsed)
            return;

        IsCollapsed = collapsed;
        _bodyMargin.Visible = !collapsed;
        _collapseIcon.IconId = collapsed ? EditorIconId.ChevronRight : EditorIconId.ChevronDown;
        ApplyPanelChrome();
        CollapsedChanged?.Invoke(collapsed);
    }

    /// <summary>
    /// Switch between clickable cursor mode (<paramref name="clickable"/> true: <c>MouseFilter.Stop</c>)
    /// and pass-through mouse-look mode (<paramref name="clickable"/> false: <c>MouseFilter.Ignore</c>
    /// across the panel subtree so no child steals events while the cursor is captured).
    /// </summary>
    public void SetInteractive(bool clickable)
    {
        IsInteractive = clickable;

        if (clickable)
        {
            MouseFilter = MouseFilterEnum.Stop;
            foreach ((Control ctrl, MouseFilterEnum saved) in _savedFilters)
            {
                if (GodotObject.IsInstanceValid(ctrl))
                    ctrl.MouseFilter = saved;
            }
            _savedFilters.Clear();
            return;
        }

        MouseFilter = MouseFilterEnum.Ignore;
        DisableSubtreeMouse(this);
    }

    /// <summary>Re-apply current interactivity after dynamically adding child controls to <see cref="Body"/>.</summary>
    public void SyncInteractivity()
    {
        if (!IsInteractive)
            DisableSubtreeMouse(this);
    }

    /// <summary>True when this panel is visible on screen and its global rect contains <paramref name="viewportPoint"/>.</summary>
    public bool ContainsPoint(Vector2 viewportPoint)
        => IsVisibleInTree() && GetGlobalRect().HasPoint(viewportPoint);

    /// <summary>Apply a new <c>cl_editor_hud_scale</c> factor to the panel's chrome and typography.</summary>
    public virtual void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        ApplyPanelChrome();
    }

    /// <summary>Re-apply panel chrome immediately (e.g. after toggling high-contrast mode).</summary>
    public void RefreshChrome() => ApplyPanelChrome();

    protected virtual void ApplyPanelChrome()
    {
        // Outer container holds zero content margin so headers or docked bars fill flush to the rim;
        // padding (.panel.pad: 10px 12px) lives on _bodyMargin instead.
        AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakePanelBox(_hudScale, _raised, padH: 0f, padV: 0f));

        SetBodyPadding(EditorHudStyle.Px(12, _hudScale), EditorHudStyle.Px(10, _hudScale));
        Body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));

        if (_hasHeader)
        {
            _headerBar.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeHeaderBox(_hudScale, IsCollapsed));
            _headerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
            _headerIcon.IconSize = EditorHudStyle.Px(13, _hudScale);
            _headerIcon.IconColor = EditorHudPalette.DimText;
            _headerTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseHeaderFontSize, _hudScale));
            _headerTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            if (EditorHudStyle.BoldFont is { } bold)
                _headerTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

            _headerMeta.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseSmallFontSize, _hudScale));
            _headerMeta.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            if (EditorHudStyle.BodyFont is { } body)
                _headerMeta.AddThemeFontOverride(EditorHudStyle.PropFont, body);

            int btnSize = EditorHudStyle.Px(18, _hudScale);
            _collapseButton.CustomMinimumSize = new Vector2(btnSize, btnSize);
            _closeButton.CustomMinimumSize = new Vector2(btnSize, btnSize);
            _collapseIcon.IconSize = EditorHudStyle.Px(11, _hudScale);
        }
    }

    /// <summary>Override the inner body margins (used by docked full-width bars like TopBar/StatusBar).</summary>
    protected void SetBodyPadding(int horizontal, int vertical)
    {
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, horizontal);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, horizontal);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, vertical);
        _bodyMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, vertical);
    }

    private void DisableSubtreeMouse(Node root)
    {
        foreach (Node child in root.GetChildren())
        {
            if (child is Control ctrl && ctrl.MouseFilter != MouseFilterEnum.Ignore)
            {
                _savedFilters.TryAdd(ctrl, ctrl.MouseFilter);
                ctrl.MouseFilter = MouseFilterEnum.Ignore;
            }
            DisableSubtreeMouse(child);
        }
    }

    private static Button MakeHeaderIconButton(string name, EditorIconRect icon, Action onPressed)
    {
        var btn = new Button
        {
            Name = name,
            Text = string.Empty,
            Flat = true,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            CustomMinimumSize = new Vector2(18, 18),
        };
        var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        center.AddChild(icon);
        btn.AddChild(center);
        btn.Pressed += onPressed;
        return btn;
    }
}

/// <summary>
/// Compact toolbar / tab / CTA button combining an optional <see cref="EditorIconRect"/>, label,
/// optional <see cref="EditorKeyCap"/> badge, and <see cref="EditorButtonRole"/> styling matching <c>mock.css</c>.
/// </summary>
public sealed partial class EditorHudButton : Button
{
    private readonly MarginContainer _margin;
    private readonly HBoxContainer _content;
    private readonly EditorIconRect _icon;
    private readonly Label _label;
    private readonly EditorKeyCap _keyCap;

    private bool _hasIcon;
    private bool _hasKeyCap;
    private bool _isActive;
    private bool _compact;
    private EditorButtonRole _role = EditorButtonRole.Default;
    private EditorSegmentPosition? _segmentPos;
    private float _hudScale = 1f;
    private Vector2 _lastAutoMin;
    private Vector2 _userMinFloor;

    public EditorHudButton()
    {
        Text = string.Empty;
        FocusMode = FocusModeEnum.None;
        MouseDefaultCursorShape = CursorShape.PointingHand;

        _margin = new MarginContainer { Name = "Margin", MouseFilter = MouseFilterEnum.Ignore };
        _margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_margin);

        _content = new HBoxContainer
        {
            Name = "Content",
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _margin.AddChild(_content);

        _icon = new EditorIconRect(EditorIconId.ToolNone, 15f, EditorHudPalette.Text) { Visible = false };
        _content.AddChild(_icon);

        _label = new Label
        {
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        _content.AddChild(_label);

        _keyCap = new EditorKeyCap { Visible = false, Compact = true };
        _content.AddChild(_keyCap);

        _margin.MinimumSizeChanged += SyncMinimumSize;
        _content.MinimumSizeChanged += SyncMinimumSize;
        _label.MinimumSizeChanged += SyncMinimumSize;
        ApplyVisuals();
    }

    public override void _Ready()
    {
        base._Ready();
        SyncMinimumSize();
        Callable.From(SyncMinimumSize).CallDeferred();
    }

    public override void _Notification(int what)
    {
        base._Notification(what);
        if (what == (int)NotificationThemeChanged || what == (int)NotificationEnterTree)
        {
            SyncMinimumSize();
            if (IsInsideTree())
                Callable.From(SyncMinimumSize).CallDeferred();
        }
    }

    public EditorHudButton(
        string? label = null,
        EditorIconId? icon = null,
        string? keyHint = null,
        bool compact = false,
        float scale = 1f) : this()
    {
        _compact = compact;
        _hudScale = EditorHudStyle.ClampScale(scale);
        if (icon.HasValue) SetIcon(icon.Value);
        if (!string.IsNullOrEmpty(label)) SetLabel(label);
        if (!string.IsNullOrEmpty(keyHint)) SetKeyHint(keyHint);
        ApplyVisuals();
    }

    /// <summary>Visual role matching <c>mock.css</c> (<c>.btn</c>, <c>.btn.primary</c>, <c>.btn.ghost</c>, tabs, flat slots).</summary>
    public EditorButtonRole Role
    {
        get => _role;
        set
        {
            if (_role == value) return;
            _role = value;
            ApplyVisuals();
        }
    }

    /// <summary>When set, joins corners cleanly inside an <see cref="EditorSegmentedControl"/>.</summary>
    internal EditorSegmentPosition? SegmentPosition
    {
        get => _segmentPos;
        set
        {
            if (_segmentPos == value) return;
            _segmentPos = value;
            ApplyVisuals();
        }
    }

    /// <summary>When true, renders the button with Xonotic orange active highlight chrome.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            ApplyVisuals();
        }
    }

    /// <summary>Compact padding mode (<c>.btn.sm</c>: 22px height, 11.5px font) for dense strips and action rows.</summary>
    public bool Compact
    {
        get => _compact;
        set
        {
            if (_compact == value) return;
            _compact = value;
            ApplyVisuals();
        }
    }

    public float HudScale
    {
        get => _hudScale;
        set
        {
            float clamped = EditorHudStyle.ClampScale(value);
            if (MathF.Abs(_hudScale - clamped) < 0.005f) return;
            _hudScale = clamped;
            ApplyVisuals();
        }
    }

    /// <summary>Align inner icon/label/keycap row (e.g. Begin for rail items, Center for pills).</summary>
    public BoxContainer.AlignmentMode ContentAlignment
    {
        get => _content.Alignment;
        set => _content.Alignment = value;
    }

    public void SetIcon(EditorIconId? icon)
    {
        _hasIcon = icon.HasValue;
        _icon.Visible = _hasIcon;
        if (icon.HasValue)
            _icon.IconId = icon.Value;
        SyncMinimumSize();
    }

    /// <summary>Put a small control, such as a strip of colors, in front of the label.</summary>
    public void SetLeading(Control control)
    {
        _content.AddChild(control);
        _content.MoveChild(control, 0);
        SyncMinimumSize();
    }

    public void SetLabel(string? text)
    {
        string value = text ?? string.Empty;
        _label.Text = value;
        _label.Visible = value.Length > 0;
        SyncMinimumSize();
    }

    /// <summary>Show a static keycap badge on the button (pass null/empty to hide).</summary>
    public void SetKeyHint(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            _hasKeyCap = false;
            _keyCap.Visible = false;
        }
        else
        {
            _hasKeyCap = true;
            _keyCap.SetKey(rawKey);
            _keyCap.Visible = true;
        }
        SyncMinimumSize();
    }

    /// <summary>Bind the button's keycap badge live to an <see cref="Vmap.EditorBinds"/> command.</summary>
    public void SetBoundCommand(string editorCommand)
    {
        _hasKeyCap = !string.IsNullOrWhiteSpace(editorCommand);
        _keyCap.Visible = _hasKeyCap;
        if (_hasKeyCap)
            _keyCap.SetCommand(editorCommand);
        SyncMinimumSize();
    }

    public override Vector2 _GetMinimumSize()
        => _margin is null ? base._GetMinimumSize() : _margin.GetCombinedMinimumSize();

    private void SyncMinimumSize()
    {
        if (_margin is null)
            return;

        Vector2 cur = CustomMinimumSize;
        if (cur.X > _lastAutoMin.X + 0.5f)
            _userMinFloor.X = cur.X;
        if (cur.Y > _lastAutoMin.Y + 0.5f)
            _userMinFloor.Y = cur.Y;

        Vector2 contentMin = _margin.GetCombinedMinimumSize();
        Vector2 next = new(
            MathF.Max(contentMin.X, _userMinFloor.X),
            MathF.Max(contentMin.Y, _userMinFloor.Y));
        _lastAutoMin = next;
        if (CustomMinimumSize != next)
            CustomMinimumSize = next;
        UpdateMinimumSize();
    }

    private StyleBoxFlat BuildBox(EditorButtonVisualState state)
        => _segmentPos.HasValue
            ? EditorHudStyle.MakeSegmentBox(state, _segmentPos.Value, _hudScale, 0f, 0f)
            : EditorHudStyle.MakeButtonBox(state, _hudScale, 0f, 0f);

    private void ApplyVisuals()
    {
        (EditorButtonVisualState normalState, EditorButtonVisualState hoverState, EditorButtonVisualState pressedState) = _role switch
        {
            EditorButtonRole.Primary => (EditorButtonVisualState.Primary, EditorButtonVisualState.PrimaryHover, EditorButtonVisualState.PrimaryPressed),
            EditorButtonRole.Blue => (EditorButtonVisualState.Blue, EditorButtonVisualState.BlueHover, EditorButtonVisualState.Blue),
            EditorButtonRole.Ghost => _isActive
                ? (EditorButtonVisualState.Active, EditorButtonVisualState.ActiveHover, EditorButtonVisualState.Pressed)
                : (EditorButtonVisualState.Ghost, EditorButtonVisualState.GhostHover, EditorButtonVisualState.Pressed),
            EditorButtonRole.Flat => _isActive
                ? (EditorButtonVisualState.Active, EditorButtonVisualState.ActiveHover, EditorButtonVisualState.Pressed)
                : (EditorButtonVisualState.Flat, EditorButtonVisualState.FlatHover, EditorButtonVisualState.Pressed),
            EditorButtonRole.TopTab => _isActive
                ? (EditorButtonVisualState.TopTabActive, EditorButtonVisualState.TopTabActive, EditorButtonVisualState.TopTabActive)
                : (EditorButtonVisualState.TopTab, EditorButtonVisualState.TopTabHover, EditorButtonVisualState.TopTabActive),
            EditorButtonRole.UnderlineTab => _isActive
                ? (EditorButtonVisualState.UnderlineTabActive, EditorButtonVisualState.UnderlineTabActive, EditorButtonVisualState.UnderlineTabActive)
                : (EditorButtonVisualState.UnderlineTab, EditorButtonVisualState.UnderlineTabHover, EditorButtonVisualState.UnderlineTabActive),
            _ => _isActive
                ? (EditorButtonVisualState.Active, EditorButtonVisualState.ActiveHover, EditorButtonVisualState.Pressed)
                : (EditorButtonVisualState.Normal, EditorButtonVisualState.Hover, EditorButtonVisualState.Pressed),
        };

        AddThemeStyleboxOverride(EditorHudStyle.PropNormal, BuildBox(normalState));
        AddThemeStyleboxOverride(EditorHudStyle.PropHover, BuildBox(hoverState));
        AddThemeStyleboxOverride(EditorHudStyle.PropPressed, BuildBox(pressedState));
        AddThemeStyleboxOverride(EditorHudStyle.PropDisabled, BuildBox(EditorButtonVisualState.Disabled));
        AddThemeStyleboxOverride(EditorHudStyle.PropFocus, BuildBox(hoverState));

        (float padHBase, float padVBase, float sepBase, float iconBase, float fontBase) = _role switch
        {
            EditorButtonRole.TopTab => (12f, 0f, 7f, 15f, 13f),
            EditorButtonRole.UnderlineTab => (10f, 5f, 6f, 14f, 12f),
            EditorButtonRole.Flat when !_label.Visible && !_hasKeyCap => (4f, 4f, 0f, 18f, 12f),
            EditorButtonRole.Primary => (_compact ? 10f : 12f, _compact ? 4f : 5f, 6f, 14f, _compact ? 12f : 13f),
            _ when _compact => (8f, 3f, 5f, 14f, 11.5f),
            _ => (12f, 5f, 7f, 15f, 12.5f),
        };

        int padH = EditorHudStyle.Px(padHBase, _hudScale);
        int padV = padVBase > 0f ? EditorHudStyle.Px(padVBase, _hudScale) : 0;
        _margin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, padH);
        _margin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, padH);
        _margin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, padV);
        _margin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, padV);
        _content.AddThemeConstantOverride(EditorHudStyle.PropSeparation, sepBase > 0f ? EditorHudStyle.Px(sepBase, _hudScale) : 0);

        _icon.IconSize = EditorHudStyle.Px(iconBase, _hudScale);
        Color iconColor = _role switch
        {
            EditorButtonRole.Primary or EditorButtonRole.Blue => EditorHudPalette.Bright,
            EditorButtonRole.TopTab => _isActive ? EditorHudPalette.Bright : EditorHudPalette.DimText,
            EditorButtonRole.UnderlineTab => _isActive ? EditorHudPalette.Bright : EditorHudPalette.DimText,
            EditorButtonRole.Flat => _isActive ? EditorHudPalette.Bright : EditorHudPalette.DimText,
            _ => _isActive ? EditorHudPalette.Accent : EditorHudPalette.Text,
        };
        _icon.IconColor = iconColor;

        Color labelColor = _role switch
        {
            EditorButtonRole.Primary or EditorButtonRole.Blue => EditorHudPalette.Bright,
            EditorButtonRole.TopTab or EditorButtonRole.UnderlineTab => _isActive ? EditorHudPalette.Bright : EditorHudPalette.DimText,
            _ => _isActive ? EditorHudPalette.Bright : EditorHudPalette.Text,
        };
        _label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(fontBase, _hudScale));
        _label.AddThemeColorOverride(EditorHudStyle.PropFontColor, labelColor);
        bool useBold = _role is EditorButtonRole.Primary or EditorButtonRole.Blue
            || (_isActive && _role is EditorButtonRole.TopTab or EditorButtonRole.Default);
        if (useBold && EditorHudStyle.BoldFont is { } bold)
            _label.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        else if (EditorHudStyle.BodyFont is { } body)
            _label.AddThemeFontOverride(EditorHudStyle.PropFont, body);

        _keyCap.Compact = true;
        _keyCap.HudScale = _hudScale;
        _keyCap.Modulate = _role == EditorButtonRole.TopTab && !_isActive
            ? new Color(1f, 1f, 1f, 0.75f)
            : Colors.White;
        SyncMinimumSize();
    }
}

/// <summary>
/// Compact pill-shaped status chip (<c>.chip</c>) or borderless inline status-bar item (<c>.status .item</c>)
/// with optional leading status dot, icon, semantic <see cref="EditorTone"/>, and click handler (backlog H1).
/// </summary>
public sealed partial class EditorHudChip : PanelContainer
{
    private readonly HBoxContainer _row;
    private readonly Panel _dot;
    private readonly EditorIconRect _icon;
    private readonly Label _label;

    private EditorTone _tone = EditorTone.Neutral;
    private bool _filled;
    private bool _flat;
    private bool _showDot;
    private bool _hovered;
    private float _hudScale = 1f;
    private Action? _clicked;

    public EditorHudChip()
    {
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        MouseFilter = MouseFilterEnum.Ignore;

        _row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        AddChild(_row);

        _dot = new Panel
        {
            Name = "Dot",
            Visible = false,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _row.AddChild(_dot);

        _icon = new EditorIconRect(EditorIconId.StatusOk, 13f, EditorHudPalette.DimText) { Visible = false };
        _row.AddChild(_icon);

        _label = new Label
        {
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _row.AddChild(_label);

        MouseEntered += OnMouseEntered;
        MouseExited += OnMouseExited;
        ApplyVisuals();
    }

    public EditorHudChip(
        string text,
        EditorTone tone = EditorTone.Neutral,
        EditorIconId? icon = null,
        Action? onClick = null,
        bool filled = false,
        float scale = 1f) : this()
    {
        _tone = tone;
        _filled = filled;
        _hudScale = EditorHudStyle.ClampScale(scale);
        _label.Text = text;
        if (icon.HasValue)
        {
            _icon.IconId = icon.Value;
            _icon.Visible = true;
        }
        Clicked = onClick;
        ApplyVisuals();
    }

    /// <summary>When true, renders borderless and transparent at rest (matching <c>.status .item</c>).</summary>
    public bool Flat
    {
        get => _flat;
        set
        {
            if (_flat == value) return;
            _flat = value;
            ApplyVisuals();
        }
    }

    /// <summary>When true, renders a 7px coloured status indicator dot before the text (matching <c>.chip .dot</c>).</summary>
    public bool ShowDot
    {
        get => _showDot;
        set
        {
            if (_showDot == value) return;
            _showDot = value;
            _dot.Visible = _showDot;
            ApplyVisuals();
        }
    }

    /// <summary>Optional click callback. When set, the chip shows a pointer cursor and hover highlight.</summary>
    public Action? Clicked
    {
        get => _clicked;
        set
        {
            _clicked = value;
            bool interactive = _clicked is not null;
            MouseFilter = interactive ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
            MouseDefaultCursorShape = interactive ? CursorShape.PointingHand : CursorShape.Arrow;
            if (!interactive)
                _hovered = false;
            ApplyVisuals();
        }
    }

    public float HudScale
    {
        get => _hudScale;
        set
        {
            float clamped = EditorHudStyle.ClampScale(value);
            if (MathF.Abs(_hudScale - clamped) < 0.005f) return;
            _hudScale = clamped;
            ApplyVisuals();
        }
    }

    public void SetText(string text) => _label.Text = text;

    public void SetIcon(EditorIconId? icon)
    {
        _icon.Visible = icon.HasValue;
        if (icon.HasValue)
            _icon.IconId = icon.Value;
    }

    public void SetTone(EditorTone tone, bool filled = false)
    {
        if (_tone == tone && _filled == filled) return;
        _tone = tone;
        _filled = filled;
        ApplyVisuals();
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (_clicked is not null
            && @event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
        {
            AcceptEvent();
            _clicked.Invoke();
        }
    }

    private void OnMouseEntered()
    {
        if (_clicked is null) return;
        _hovered = true;
        ApplyVisuals();
    }

    private void OnMouseExited()
    {
        if (!_hovered) return;
        _hovered = false;
        ApplyVisuals();
    }

    private void ApplyVisuals()
    {
        Color accent = EditorHudPalette.ForTone(_tone);
        AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakeChipBox(accent, _hudScale, _filled, _hovered, _flat));

        _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));

        if (_showDot)
        {
            int dotPx = EditorHudStyle.Px(7, _hudScale);
            _dot.CustomMinimumSize = new Vector2(dotPx, dotPx);
            var dotSb = new StyleBoxFlat
            {
                BgColor = _tone == EditorTone.Neutral ? EditorHudPalette.FaintText : accent,
                AntiAliasing = true,
            };
            dotSb.SetCornerRadiusAll(Math.Max(1, dotPx / 2));
            _dot.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, dotSb);
        }

        _icon.IconSize = EditorHudStyle.Px(13, _hudScale);
        _icon.IconColor = _tone == EditorTone.Neutral ? EditorHudPalette.DimText : accent;

        _label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale));
        Color textColor = _flat
            ? (_tone == EditorTone.Neutral ? EditorHudPalette.Text : accent)
            : (_tone == EditorTone.Neutral ? EditorHudPalette.Text : EditorHudPalette.Bright);
        _label.AddThemeColorOverride(EditorHudStyle.PropFontColor, textColor);
        if (_filled && !_flat && EditorHudStyle.BoldFont is { } bold)
            _label.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        else if (EditorHudStyle.BodyFont is { } body)
            _label.AddThemeFontOverride(EditorHudStyle.PropFont, body);
    }
}

/// <summary>One option inside an <see cref="EditorSegmentedControl"/>.</summary>
public readonly record struct EditorSegmentItem(
    string Id,
    string Label,
    EditorIconId? Icon = null,
    string? KeyHint = null,
    string? Tooltip = null);

/// <summary>
/// Connected mutually-exclusive horizontal strip matching <c>.seg</c> in <c>mock.css</c> (backlog H1, used by H2/H3).
/// </summary>
public sealed partial class EditorSegmentedControl : HBoxContainer
{
    private readonly List<(string Id, EditorHudButton Button)> _buttons = new();
    private string _selectedId = string.Empty;
    private float _hudScale = 1f;
    private EditorButtonRole _itemRole = EditorButtonRole.Default;

    public EditorSegmentedControl()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        ApplySpacing();
    }

    /// <summary>Identifier of the currently active segment, or empty if none is selected.</summary>
    public string SelectedId => _selectedId;

    /// <summary>Optional role override for child segment buttons (e.g. <see cref="EditorButtonRole.UnderlineTab"/>).</summary>
    public EditorButtonRole ItemRole
    {
        get => _itemRole;
        set
        {
            if (_itemRole == value) return;
            _itemRole = value;
            ApplySpacing();
            for (int i = 0; i < _buttons.Count; i++)
            {
                _buttons[i].Button.Role = _itemRole;
                _buttons[i].Button.SegmentPosition = _itemRole == EditorButtonRole.Default
                    ? ResolvePosition(i, _buttons.Count)
                    : null;
            }
        }
    }

    /// <summary>Raised when the user clicks a different segment (or <see cref="Select"/> is called with <c>notify: true</c>).</summary>
    public event Action<string>? SelectionChanged;

    public float HudScale
    {
        get => _hudScale;
        set
        {
            float clamped = EditorHudStyle.ClampScale(value);
            if (MathF.Abs(_hudScale - clamped) < 0.005f) return;
            _hudScale = clamped;
            ApplySpacing();
            foreach ((_, EditorHudButton btn) in _buttons)
                btn.HudScale = _hudScale;
        }
    }

    /// <summary>Replace the segment strip with <paramref name="items"/>.</summary>
    public void SetItems(IReadOnlyList<EditorSegmentItem> items)
    {
        _buttons.Clear();
        while (GetChildCount() > 0)
        {
            Node child = GetChild(0);
            RemoveChild(child);
            child.QueueFree();
        }

        for (int i = 0; i < items.Count; i++)
        {
            EditorSegmentItem item = items[i];
            string id = item.Id;
            var btn = new EditorHudButton(item.Label, item.Icon, item.KeyHint, compact: true, scale: _hudScale)
            {
                Role = _itemRole,
                SegmentPosition = _itemRole == EditorButtonRole.Default ? ResolvePosition(i, items.Count) : null,
                TooltipText = item.Tooltip ?? string.Empty,
                IsActive = string.Equals(id, _selectedId, StringComparison.Ordinal),
            };
            btn.Pressed += () => Select(id, notify: true);
            AddChild(btn);
            _buttons.Add((id, btn));
        }
    }

    /// <summary>Select the segment matching <paramref name="id"/>.</summary>
    public void Select(string id, bool notify = false)
    {
        bool changed = !string.Equals(_selectedId, id, StringComparison.Ordinal);
        _selectedId = id;

        for (int i = 0; i < _buttons.Count; i++)
            _buttons[i].Button.IsActive = string.Equals(_buttons[i].Id, _selectedId, StringComparison.Ordinal);

        if (notify && changed)
            SelectionChanged?.Invoke(_selectedId);
    }

    private void ApplySpacing()
        => AddThemeConstantOverride(
            EditorHudStyle.PropSeparation,
            _itemRole == EditorButtonRole.UnderlineTab ? EditorHudStyle.Px(2, _hudScale) : 0);

    private static EditorSegmentPosition ResolvePosition(int index, int count)
    {
        if (count <= 1) return EditorSegmentPosition.Only;
        if (index == 0) return EditorSegmentPosition.First;
        if (index == count - 1) return EditorSegmentPosition.Last;
        return EditorSegmentPosition.Middle;
    }
}
