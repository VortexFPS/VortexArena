using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Floating / left-docked visibility filter panel for hiding whole kinds of map objects
/// (backlog T14: curves, detail, triggers, lights, world, entities, blocks) with a quick
/// "Show All" reset button.
///
/// Built on <see cref="EditorHudPanel"/> and <see cref="EditorHudStyle"/> with zero <c>_Process</c>
/// overhead — synchronized from <see cref="EditorHudShell"/> only when <see cref="VmapVisibility.Version"/>
/// changes. Every switch routes through the <c>editor_filter</c> console command so panel clicks and
/// console bindings stay one code path.
/// </summary>
public sealed partial class EditorFilterPanel : EditorHudPanel
{
    public const float BaseWidthPx = 216f;
    public const float LeftOffsetPx = 74f;
    public const float TopOffsetPx = 104f;

    private sealed class FilterRow
    {
        public required string Token { get; init; }
        public required string LabelText { get; init; }
        public required Func<VmapVisibility, bool> IsHidden { get; init; }
        public required HBoxContainer Container { get; init; }
        public required Label NameLabel { get; init; }
        public required CheckButton Toggle { get; init; }
    }

    private readonly List<FilterRow> _rows = new(7);
    private readonly HSeparator _footerSep;
    private readonly EditorHudButton _showAllButton;

    private bool _isOpen;
    private bool _suppressSignals;
    private int _lastVisibilityVersion = -1;
    private VmapVisibility? _lastVisibility;

    public EditorFilterPanel() : this(null)
    {
    }

    public EditorFilterPanel(Action<string>? executeCommand)
    {
        PanelId = "filter_panel";
        CommandSink = executeCommand;
        Visible = false;
        SetRaised(true);
        ConfigureHeader(
            title: "Filter",
            icon: EditorIconId.ActionHide,
            collapsible: true,
            closable: true,
            onClose: () => SetOpen(false));

        AddFilterRow("world", "World brushes", v => v.HideWorld);
        AddFilterRow("detail", "Detail brushes", v => v.HideDetail);
        AddFilterRow("curves", "Curves (patches)", v => v.HideCurves);
        AddFilterRow("entities", "Entities", v => v.HideEntities);
        AddFilterRow("lights", "Lights", v => v.HideLights);
        AddFilterRow("triggers", "Triggers", v => v.HideTriggers);
        AddFilterRow("blocks", "Blocks", v => v.HideBlocks);

        _footerSep = new HSeparator { MouseFilter = MouseFilterEnum.Ignore };
        Body.AddChild(_footerSep);

        _showAllButton = new EditorHudButton("Show All", EditorIconId.ActionShowAll, compact: true)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TooltipText = "Clear all kind filters and show every object kind (editor_filter all)",
        };
        _showAllButton.Pressed += () => CommandSink?.Invoke("editor_filter all");
        Body.AddChild(_showAllButton);

        ApplyPanelChrome();
    }

    /// <summary>Console command sink routed from <see cref="EditorHudShell"/>.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>True when the user has opened the filter panel (independent of global HUD hide).</summary>
    public bool IsOpen => _isOpen;

    /// <summary>Raised when <see cref="IsOpen"/> changes.</summary>
    public event Action<bool>? OpenChanged;

    public void Open() => SetOpen(true);

    public void Close() => SetOpen(false);

    public void Toggle() => SetOpen(!_isOpen);

    public void SetOpen(bool open)
    {
        if (_isOpen == open)
            return;
        _isOpen = open;
        Visible = open;
        if (open)
            _lastVisibilityVersion = -1;
        OpenChanged?.Invoke(open);
    }

    /// <summary>
    /// Refresh toggle states from <paramref name="visibility"/> when its version changed.
    /// Zero work on steady frames.
    /// </summary>
    public void Sync(VmapVisibility? visibility, bool shellActive, bool hudPanelsVisible)
    {
        bool wantVisible = shellActive && hudPanelsVisible && _isOpen;
        if (Visible != wantVisible)
            Visible = wantVisible;

        if (!wantVisible || visibility is null)
            return;

        if (ReferenceEquals(visibility, _lastVisibility) && visibility.Version == _lastVisibilityVersion)
            return;

        _lastVisibility = visibility;
        _lastVisibilityVersion = visibility.Version;

        _suppressSignals = true;
        try
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                FilterRow row = _rows[i];
                bool hidden = row.IsHidden(visibility);
                // Toggle ON = kind shown, OFF = kind hidden.
                row.Toggle.SetPressedNoSignal(!hidden);
                row.NameLabel.AddThemeColorOverride(
                    EditorHudStyle.PropFontColor,
                    hidden ? EditorHudPalette.DimText : EditorHudPalette.Text);
            }

            bool anyHidden = visibility.HasKindFilters || visibility.ExplicitHiddenCount > 0;
            _showAllButton.IsActive = anyHidden;
            _showAllButton.Disabled = !anyHidden;
        }
        finally
        {
            _suppressSignals = false;
        }
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (_rows is null)
            return;

        float s = HudScale;
        int width = EditorHudStyle.Px(BaseWidthPx, s);
        int left = EditorHudStyle.Px(LeftOffsetPx, s);
        int top = EditorHudStyle.Px(TopOffsetPx, s);

        AnchorLeft = 0f;
        AnchorRight = 0f;
        AnchorTop = 0f;
        AnchorBottom = 0f;
        OffsetLeft = left;
        OffsetTop = top;
        OffsetRight = left + width;
        OffsetBottom = top;
        CustomMinimumSize = new Vector2(width, 0f);
        GrowHorizontal = GrowDirection.End;
        GrowVertical = GrowDirection.End;

        int bodyFont = EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s);
        for (int i = 0; i < _rows.Count; i++)
        {
            FilterRow row = _rows[i];
            row.Container.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(6, s));
            row.NameLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, bodyFont);
        }

        if (_showAllButton is not null)
            _showAllButton.HudScale = s;
    }

    private void AddFilterRow(string token, string labelText, Func<VmapVisibility, bool> isHidden)
    {
        var row = new HBoxContainer
        {
            Name = $"Row_{token}",
            MouseFilter = MouseFilterEnum.Ignore,
        };

        var label = new Label
        {
            Text = labelText,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        row.AddChild(label);

        var toggle = new CheckButton
        {
            Name = $"Toggle_{token}",
            ButtonPressed = true,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            TooltipText = $"Show or hide {labelText.ToLowerInvariant()} (editor_filter {token})",
        };
        toggle.Toggled += pressed =>
        {
            if (_suppressSignals)
                return;
            // pressed == true means visible (hide = 0); pressed == false means hidden (hide = 1).
            CommandSink?.Invoke($"editor_filter {token} {(pressed ? "0" : "1")}");
        };
        row.AddChild(toggle);

        Body.AddChild(row);
        _rows.Add(new FilterRow
        {
            Token = token,
            LabelText = labelText,
            IsHidden = isHidden,
            Container = row,
            NameLabel = label,
            Toggle = toggle,
        });
    }
}
