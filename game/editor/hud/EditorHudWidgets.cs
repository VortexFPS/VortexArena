using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Reusable Control-based base panel for all map-editor HUD surfaces (backlog H1, foundation for H2–H10).
///
/// Provides a dark translucent framed container, optional collapsible header bar, a <see cref="Body"/>
/// content stack, hit-testing (<see cref="ContainsPoint"/>), and cursor-mode interactivity switching
/// (<see cref="SetInteractive"/>) so panels pass all pointer input cleanly through to mouse-look while
/// captured and become clickable the instant cursor mode frees the pointer.
/// </summary>
public partial class EditorHudPanel : PanelContainer
{
    private readonly VBoxContainer _outer;
    private readonly PanelContainer _headerBar;
    private readonly HBoxContainer _headerRow;
    private readonly EditorIconRect _headerIcon;
    private readonly Label _headerTitle;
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

        _headerIcon = new EditorIconRect(EditorIconId.ToolNone, 14f, EditorHudPalette.Accent) { Visible = false };
        _headerRow.AddChild(_headerIcon);

        _headerTitle = new Label
        {
            Name = "Title",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _headerRow.AddChild(_headerTitle);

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

    /// <summary>Configure (or update) the panel's optional header bar.</summary>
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
        _headerTitle.Text = title;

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
    public void SetHeaderTitle(string title) => _headerTitle.Text = title;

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
        // Outer container holds zero content margin when a header is present so the header fills flush to
        // the top rim; padding lives on _bodyMargin instead.
        AddThemeStyleboxOverride(
            EditorHudStyle.PropPanel,
            EditorHudStyle.MakePanelBox(_hudScale, _raised, padH: 0f, padV: 0f));

        int pad = EditorHudStyle.Px(8, _hudScale);
        SetBodyPadding(pad, pad);
        Body.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));

        if (_hasHeader)
        {
            _headerBar.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakeHeaderBox(_hudScale, IsCollapsed));
            _headerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, _hudScale));
            _headerIcon.IconSize = EditorHudStyle.Px(14, _hudScale);
            _headerTitle.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseHeaderFontSize, _hudScale));
            _headerTitle.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
            if (EditorHudStyle.BoldFont is { } bold)
                _headerTitle.AddThemeFontOverride(EditorHudStyle.PropFont, bold);

            int btnSize = EditorHudStyle.Px(20, _hudScale);
            _collapseButton.CustomMinimumSize = new Vector2(btnSize, btnSize);
            _closeButton.CustomMinimumSize = new Vector2(btnSize, btnSize);
            _collapseIcon.IconSize = EditorHudStyle.Px(12, _hudScale);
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
            CustomMinimumSize = new Vector2(20, 20),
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
/// Compact toolbar / tool-rail button combining an optional <see cref="EditorIconRect"/>, label,
/// optional <see cref="EditorKeyCap"/> badge (static or live-bound via <see cref="Vmap.EditorBinds"/>),
/// and an orange <see cref="IsActive"/> highlight state (backlog H1).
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

        _icon = new EditorIconRect(EditorIconId.ToolNone, 16f, EditorHudPalette.Text) { Visible = false };
        _content.AddChild(_icon);

        _label = new Label
        {
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
            Visible = false,
        };
        _content.AddChild(_label);

        _keyCap = new EditorKeyCap { Visible = false };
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

    /// <summary>Compact padding mode for dense tool rails and segmented pill strips.</summary>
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

    /// <summary>
    /// Godot 4's native C++ <c>Button::get_minimum_size()</c> does not invoke script <c>_GetMinimumSize</c>,
    /// so we mirror the child <see cref="MarginContainer"/>'s combined minimum size into
    /// <see cref="Control.CustomMinimumSize"/> whenever content, scale, or theme fonts update.
    /// </summary>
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

    private void ApplyVisuals()
    {
        // Zero content margin on the button StyleBox itself because _margin supplies the exact padding.
        EditorButtonVisualState normalState = _isActive ? EditorButtonVisualState.Active : EditorButtonVisualState.Normal;
        EditorButtonVisualState hoverState = _isActive ? EditorButtonVisualState.ActiveHover : EditorButtonVisualState.Hover;

        AddThemeStyleboxOverride(EditorHudStyle.PropNormal, EditorHudStyle.MakeButtonBox(normalState, _hudScale, 0f, 0f));
        AddThemeStyleboxOverride(EditorHudStyle.PropHover, EditorHudStyle.MakeButtonBox(hoverState, _hudScale, 0f, 0f));
        AddThemeStyleboxOverride(EditorHudStyle.PropPressed, EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Pressed, _hudScale, 0f, 0f));
        AddThemeStyleboxOverride(EditorHudStyle.PropDisabled, EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Disabled, _hudScale, 0f, 0f));
        AddThemeStyleboxOverride(EditorHudStyle.PropFocus, EditorHudStyle.MakeButtonBox(hoverState, _hudScale, 0f, 0f));

        int padH = EditorHudStyle.Px(_compact ? 6f : 9f, _hudScale);
        int padV = EditorHudStyle.Px(_compact ? 4f : 5f, _hudScale);
        _margin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, padH);
        _margin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, padH);
        _margin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, padV);
        _margin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, padV);
        _content.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(_compact ? 5f : 6f, _hudScale));

        _icon.IconSize = EditorHudStyle.Px(_compact ? 14f : 16f, _hudScale);
        _icon.IconColor = _isActive ? EditorHudPalette.Accent : EditorHudPalette.Text;

        _label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, _hudScale));
        _label.AddThemeColorOverride(EditorHudStyle.PropFontColor, _isActive ? EditorHudPalette.Bright : EditorHudPalette.Text);
        if (_isActive && EditorHudStyle.BoldFont is { } bold)
            _label.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        else if (EditorHudStyle.BodyFont is { } body)
            _label.AddThemeFontOverride(EditorHudStyle.PropFont, body);

        _keyCap.HudScale = _hudScale;
        SyncMinimumSize();
    }
}

/// <summary>
/// Compact pill-shaped status chip with an optional icon, text label, semantic <see cref="EditorTone"/>,
/// and optional click handler (backlog H1).
/// </summary>
public sealed partial class EditorHudChip : PanelContainer
{
    private readonly HBoxContainer _row;
    private readonly EditorIconRect _icon;
    private readonly Label _label;

    private EditorTone _tone = EditorTone.Neutral;
    private bool _filled;
    private bool _hovered;
    private float _hudScale = 1f;
    private Action? _clicked;

    public EditorHudChip()
    {
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        MouseFilter = MouseFilterEnum.Ignore;

        _row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        AddChild(_row);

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
            EditorHudStyle.MakeChipBox(accent, _hudScale, _filled, _hovered));

        _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, _hudScale));
        _icon.IconSize = EditorHudStyle.Px(13, _hudScale);
        _icon.IconColor = _tone == EditorTone.Neutral ? EditorHudPalette.DimText : accent;

        _label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _hudScale));
        _label.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            _tone == EditorTone.Neutral ? EditorHudPalette.Text : EditorHudPalette.Bright);
        if (_filled && EditorHudStyle.BoldFont is { } bold)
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
/// Mutually-exclusive horizontal pill strip for mode bars and workspace switchers (backlog H1, used by H2/H3).
/// </summary>
public sealed partial class EditorSegmentedControl : HBoxContainer
{
    private readonly List<(string Id, EditorHudButton Button)> _buttons = new();
    private string _selectedId = string.Empty;
    private float _hudScale = 1f;

    public EditorSegmentedControl()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        ApplySpacing();
    }

    /// <summary>Identifier of the currently active segment, or empty if none is selected.</summary>
    public string SelectedId => _selectedId;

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
        => AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(3, _hudScale));
}
