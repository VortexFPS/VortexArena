using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Radiant;

/// <summary>
/// Radiant workspace top menu bar and compact icon toolbar (backlog R4).
///
/// Hosts all nine pull-down menus (<c>File</c>, <c>Edit</c>, <c>View</c>, <c>Filter</c>, <c>Modify</c>,
/// <c>Brush</c>, <c>Curve</c>, <c>Textures</c>, <c>Help</c>) with live <see cref="EditorBinds"/> shortcut
/// labels and a wrapping icon toolbar built on <see cref="EditorIconRect"/> and <see cref="EditorHudStyle"/>.
/// Every hovered menu item and toolbar button emits a plain-English explanation via
/// <see cref="HoverExplanationChanged"/> so the Radiant status bar explains every action before click.
/// Event-driven: zero <c>_Process</c> nodes and zero raw string-keyed Godot calls.
/// </summary>
public sealed partial class EditorRadiantChrome : EditorHudPanel
{
    private static readonly StringName PropHSeparation = new("h_separation");
    private static readonly StringName PropVSeparation = new("v_separation");

    private readonly bool _initialized;
    private readonly VBoxContainer _stack;
    private readonly HBoxContainer _menuRow;
    private readonly HSeparator _divider;
    private readonly HFlowContainer _toolbarFlow;

    private readonly List<MenuEntryBinding> _menus = new();
    private readonly List<ToolbarButtonBinding> _toolbarButtons = new();
    private readonly List<VSeparator> _toolbarDividers = new();

    private EditorTool _activeTool = EditorTool.Select;
    private ToolMode _activeMode = ToolMode.Object;
    private bool _bindsSubscribed;

    public EditorRadiantChrome() : this(null)
    {
    }

    public EditorRadiantChrome(Action<string>? commandSink)
    {
        CommandSink = commandSink;
        PanelId = "radiant.chrome";
        Name = "EditorRadiantChrome";
        SizeFlagsHorizontal = SizeFlags.ExpandFill;

        _stack = new VBoxContainer
        {
            Name = "ChromeStack",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        Body.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        Body.AddChild(_stack);

        _menuRow = new HBoxContainer
        {
            Name = "MenuBarRow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _stack.AddChild(_menuRow);

        _divider = new HSeparator
        {
            Name = "MenuToolbarDivider",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _stack.AddChild(_divider);

        _toolbarFlow = new HFlowContainer
        {
            Name = "ToolbarFlow",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _stack.AddChild(_toolbarFlow);

        BuildMenuBar();
        BuildToolbar();

        _initialized = true;
        ApplyPanelChrome();
    }

    /// <summary>Console command sink invoked when a menu item or toolbar button is activated.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>
    /// Raised whenever the pointer enters or leaves a menu item or toolbar button.
    /// Emits a formatted plain-English explanation sentence (or empty string on exit).
    /// </summary>
    public event Action<string>? HoverExplanationChanged;

    /// <summary>
    /// Raised with structured <c>(label, explanation, shortcut)</c> details on hover,
    /// or three empty strings when hover clears.
    /// </summary>
    public event Action<string, string, string>? HoverDetailChanged;

    public override void _EnterTree()
    {
        base._EnterTree();
        if (!_bindsSubscribed)
        {
            EditorBinds.Changed += OnBindsChanged;
            _bindsSubscribed = true;
        }
        RefreshLiveShortcuts();
    }

    public override void _ExitTree()
    {
        if (_bindsSubscribed)
        {
            EditorBinds.Changed -= OnBindsChanged;
            _bindsSubscribed = false;
        }
        base._ExitTree();
    }

    /// <summary>Update active-state highlights on toolbar tool/mode buttons (change-gated).</summary>
    public void Sync(EditorTool activeTool, ToolMode activeMode)
    {
        if (_activeTool == activeTool && _activeMode == activeMode)
            return;

        _activeTool = activeTool;
        _activeMode = activeMode;
        UpdateActiveButtons();
    }

    /// <summary>Re-query live shortcuts from <see cref="EditorBinds"/> across every menu item and toolbar button.</summary>
    public void RefreshLiveShortcuts()
    {
        for (int i = 0; i < _menus.Count; i++)
            PopulatePopupMenu(_menus[i]);

        for (int i = 0; i < _toolbarButtons.Count; i++)
        {
            ToolbarButtonBinding binding = _toolbarButtons[i];
            string shortcut = ResolveRadiantShortcut(binding.Spec.EffectiveBindCommand, binding.Spec.ShortcutHint);
            binding.ResolvedShortcut = shortcut;
            binding.Button.TooltipText = shortcut.Length > 0
                ? $"{binding.Spec.Label} ({shortcut})\n{binding.Spec.Explanation}"
                : $"{binding.Spec.Label}\n{binding.Spec.Explanation}";
        }
    }

    protected override void ApplyPanelChrome()
    {
        base.ApplyPanelChrome();
        if (!_initialized)
            return;

        float s = HudScale;
        var chromeBox = EditorHudStyle.MakeDockedBarBox(topEdge: true, s);
        chromeBox.BgColor = new Color(10f / 255f, 16f / 255f, 27f / 255f, 0.98f);
        AddThemeStyleboxOverride(EditorHudStyle.PropPanel, chromeBox);
        SetBodyPadding(EditorHudStyle.Px(8, s), EditorHudStyle.Px(2, s));

        _stack.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));
        _menuRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));
        _toolbarFlow.AddThemeConstantOverride(PropHSeparation, EditorHudStyle.Px(2, s));
        _toolbarFlow.AddThemeConstantOverride(PropVSeparation, EditorHudStyle.Px(2, s));

        int menuFontPx = EditorHudStyle.Px(12.5f, s);
        StyleBoxFlat menuNormal = EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Flat, s, padH: 9f, padV: 3f);
        StyleBoxFlat menuHover = EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Hover, s, padH: 9f, padV: 3f);
        menuHover.BgColor = EditorHudPalette.InfoSoft;
        menuHover.BorderColor = Colors.Transparent;
        StyleBoxFlat menuPressed = EditorHudStyle.MakeButtonBox(EditorButtonVisualState.Active, s, padH: 9f, padV: 3f);

        for (int i = 0; i < _menus.Count; i++)
        {
            MenuButton mb = _menus[i].Button;
            mb.AddThemeStyleboxOverride(EditorHudStyle.PropNormal, menuNormal);
            mb.AddThemeStyleboxOverride(EditorHudStyle.PropHover, menuHover);
            mb.AddThemeStyleboxOverride(EditorHudStyle.PropPressed, menuPressed);
            mb.AddThemeStyleboxOverride(EditorHudStyle.PropFocus, menuHover);
            mb.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, menuFontPx);
            mb.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
            mb.AddThemeColorOverride(EditorHudStyle.PropFontHoverColor, EditorHudPalette.Bright);
        }

        int btnW = EditorHudStyle.Px(30, s);
        int btnH = EditorHudStyle.Px(28, s);
        for (int i = 0; i < _toolbarButtons.Count; i++)
        {
            EditorHudButton btn = _toolbarButtons[i].Button;
            btn.Role = EditorButtonRole.Flat;
            btn.HudScale = s;
            btn.CustomMinimumSize = new Vector2(btnW, btnH);
        }

        int divH = EditorHudStyle.Px(20, s);
        for (int i = 0; i < _toolbarDividers.Count; i++)
            _toolbarDividers[i].CustomMinimumSize = new Vector2(EditorHudStyle.Px(6, s), divH);
    }

    private void BuildMenuBar()
    {
        IReadOnlyList<EditorRadiantMenuSpec> specs = EditorRadiantChromeCatalog.Menus;
        for (int m = 0; m < specs.Count; m++)
        {
            EditorRadiantMenuSpec spec = specs[m];
            var menuButton = new MenuButton
            {
                Name = $"Menu_{spec.Id}",
                Text = spec.Title,
                Flat = false,
                FocusMode = FocusModeEnum.None,
                MouseDefaultCursorShape = CursorShape.PointingHand,
                SwitchOnHover = true,
            };

            PopupMenu popup = menuButton.GetPopup();
            var binding = new MenuEntryBinding(spec, menuButton, popup);

            menuButton.MouseEntered += () =>
                EmitHover(spec.Title, $"Open the {spec.Title} menu to browse related Radiant actions.", string.Empty);
            menuButton.MouseExited += ClearHover;

            popup.IdFocused += id => OnMenuItemFocused(binding, (int)id);
            popup.IdPressed += id => OnMenuItemPressed(binding, (int)id);
            popup.PopupHide += ClearHover;

            PopulatePopupMenu(binding);
            _menuRow.AddChild(menuButton);
            _menus.Add(binding);
        }
    }

    private void PopulatePopupMenu(MenuEntryBinding binding)
    {
        PopupMenu popup = binding.Popup;
        popup.Clear();
        binding.ActionableById.Clear();

        int nextId = 1;
        IReadOnlyList<EditorRadiantMenuItemSpec> items = binding.Spec.Items;
        for (int i = 0; i < items.Count; i++)
        {
            EditorRadiantMenuItemSpec item = items[i];
            if (item.IsSeparator)
            {
                popup.AddSeparator();
                continue;
            }

            int id = nextId++;
            string shortcut = ResolveRadiantShortcut(item.EffectiveBindCommand, item.FallbackShortcut);
            string display = shortcut.Length > 0 ? $"{item.Label}    [{shortcut}]" : item.Label;
            popup.AddItem(display, id);
            popup.SetItemTooltip(popup.GetItemIndex(id), item.Explanation);
            binding.ActionableById[id] = (item, shortcut);
        }
    }

    private void BuildToolbar()
    {
        IReadOnlyList<EditorRadiantToolbarButtonSpec> specs = EditorRadiantChromeCatalog.ToolbarButtons;
        string? lastGroup = null;

        for (int i = 0; i < specs.Count; i++)
        {
            EditorRadiantToolbarButtonSpec spec = specs[i];
            if (lastGroup is not null && !string.Equals(lastGroup, spec.Group, StringComparison.Ordinal))
            {
                var sep = new VSeparator
                {
                    Name = $"Sep_{spec.Group}",
                    MouseFilter = MouseFilterEnum.Ignore,
                    SizeFlagsVertical = SizeFlags.ShrinkCenter,
                };
                _toolbarFlow.AddChild(sep);
                _toolbarDividers.Add(sep);
            }
            lastGroup = spec.Group;

            var btn = new EditorHudButton(
                label: null,
                icon: spec.IconId,
                keyHint: null,
                compact: true,
                scale: HudScale)
            {
                Name = $"Tb_{spec.Id}",
            };

            string shortcut = ResolveRadiantShortcut(spec.EffectiveBindCommand, spec.ShortcutHint);
            btn.TooltipText = shortcut.Length > 0
                ? $"{spec.Label} ({shortcut})\n{spec.Explanation}"
                : $"{spec.Label}\n{spec.Explanation}";

            var binding = new ToolbarButtonBinding(spec, btn, shortcut);
            btn.Pressed += () => DispatchCommand(spec.Command);
            btn.MouseEntered += () => EmitHover(spec.Label, spec.Explanation, binding.ResolvedShortcut);
            btn.MouseExited += ClearHover;

            _toolbarFlow.AddChild(btn);
            _toolbarButtons.Add(binding);
        }

        UpdateActiveButtons();
    }

    private void UpdateActiveButtons()
    {
        for (int i = 0; i < _toolbarButtons.Count; i++)
        {
            ToolbarButtonBinding b = _toolbarButtons[i];
            bool active = (b.Spec.ActiveForTool.HasValue && b.Spec.ActiveForTool.Value == _activeTool)
                || (b.Spec.ActiveForMode.HasValue && b.Spec.ActiveForMode.Value == _activeMode);
            b.Button.IsActive = active;
        }
    }

    private void OnMenuItemFocused(MenuEntryBinding binding, int id)
    {
        if (binding.ActionableById.TryGetValue(id, out (EditorRadiantMenuItemSpec Spec, string Shortcut) entry))
            EmitHover(entry.Spec.Label, entry.Spec.Explanation, entry.Shortcut);
    }

    private void OnMenuItemPressed(MenuEntryBinding binding, int id)
    {
        ClearHover();
        if (binding.ActionableById.TryGetValue(id, out (EditorRadiantMenuItemSpec Spec, string _) entry))
            DispatchCommand(entry.Spec.Command);
    }

    private void DispatchCommand(string command)
    {
        if (!string.IsNullOrWhiteSpace(command))
            CommandSink?.Invoke(command);
    }

    private void EmitHover(string label, string explanation, string shortcut)
    {
        HoverDetailChanged?.Invoke(label, explanation, shortcut);
        HoverExplanationChanged?.Invoke(EditorRadiantStatusModel.FormatHoverExplanation(label, explanation, shortcut));
    }

    private void ClearHover()
    {
        HoverDetailChanged?.Invoke(string.Empty, string.Empty, string.Empty);
        HoverExplanationChanged?.Invoke(string.Empty);
    }

    private void OnBindsChanged() => RefreshLiveShortcuts();

    private static string ResolveRadiantShortcut(string bindLookupCommand, string fallback)
        => EditorRadiantChromeCatalog.ResolveShortcut(
            bindLookupCommand,
            fallback,
            cmd => EditorBinds.RawKeyForWorkspace(EditorWorkspace.Radiant, cmd));

    private sealed class MenuEntryBinding
    {
        public MenuEntryBinding(EditorRadiantMenuSpec spec, MenuButton button, PopupMenu popup)
        {
            Spec = spec;
            Button = button;
            Popup = popup;
        }

        public EditorRadiantMenuSpec Spec { get; }
        public MenuButton Button { get; }
        public PopupMenu Popup { get; }
        public Dictionary<int, (EditorRadiantMenuItemSpec Spec, string Shortcut)> ActionableById { get; } = new();
    }

    private sealed class ToolbarButtonBinding
    {
        public ToolbarButtonBinding(EditorRadiantToolbarButtonSpec spec, EditorHudButton button, string resolvedShortcut)
        {
            Spec = spec;
            Button = button;
            ResolvedShortcut = resolvedShortcut;
        }

        public EditorRadiantToolbarButtonSpec Spec { get; }
        public EditorHudButton Button { get; }
        public string ResolvedShortcut { get; set; }
    }
}
