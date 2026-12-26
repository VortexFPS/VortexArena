using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Input;
using VortexArena.Game.Hud;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Interactive visual customizer for the multi-layer radial weapon wheel. Renders the wheel with the exact same
/// <see cref="WeaponWheelRenderer"/> used in-game, letting players click slices, drag-and-drop to swap,
/// right-click to clear, resize slice counts (4–12), manage up to 4 layers, rename layers, switch layout presets,
/// and preview display styles live.
/// </summary>
public sealed partial class WeaponWheelEditor : VBoxContainer
{
    private readonly Action _onClose;
    private WeaponWheelConfig _config;
    private int _activeLayer;
    private int _selectedSlot;

    private HBoxContainer _layerBar = null!;
    private LineEdit _layerNameEdit = null!;
    private Label _sliceCountLabel = null!;
    private VxButton _removeLayerBtn = null!;
    private VxButton _lessSlicesBtn = null!;
    private VxButton _moreSlicesBtn = null!;
    private WheelCanvas _canvas = null!;
    private VBoxContainer _paletteList = null!;
    private Label _slotSummary = null!;
    private VxSegment _displaySegment = null!;
    private VxButton _doneBtn = null!;

    public Control InitialFocus => _doneBtn;

    private bool _suppressNameSignal;

    public WeaponWheelEditor(Action onClose)
    {
        _onClose = onClose;
        _config = WeaponWheelConfig.Load(MenuState.Cvars);
        AddThemeConstantOverride("separation", Vx.P(14));
        Build();
        RefreshAll();
    }

    private void Build()
    {
        // ---- Row 1: Layer tabs + Preset buttons ----
        _layerBar = Vx.Row(6f);
        var presetCore = new VxButton("Core (10)", VxButton.Kind.Plain, 3, () => ApplyPreset(WeaponWheelConfig.PresetCore10));
        var presetWide = new VxButton("Wide (8)", VxButton.Kind.Plain, 3, () => ApplyPreset(WeaponWheelConfig.PresetWide8));
        var topRow = Vx.Row(12f,
            _layerBar,
            Spacer(),
            Vx.T("Preset:", Vx.Face.Semi, 18f, Vx.Muted),
            presetCore,
            presetWide);
        AddChild(topRow);

        // ---- Row 2: Active layer controls (rename, slice count, delete, display preview) ----
        _layerNameEdit = new LineEdit
        {
            CustomMinimumSize = new Vector2(Vx.F(220), Vx.F(36)),
            PlaceholderText = "Layer name",
            MaxLength = 24,
        };
        _layerNameEdit.TextChanged += text =>
        {
            if (_suppressNameSignal) return;
            _config.Layers[_activeLayer].Name = WheelLayer.SanitizeName(text);
            SaveConfig();
            RebuildLayerBar();
            RebuildPalette();
            _canvas.QueueRedraw();
        };

        _lessSlicesBtn = new VxButton("−", VxButton.Kind.Plain, 3, () => ResizeLayer(-1), 36f, translate: false);
        _sliceCountLabel = Vx.Data("10 slices", Vx.Face.Semi, 18f, Vx.Frost);
        _sliceCountLabel.CustomMinimumSize = new Vector2(Vx.F(92), 0f);
        _sliceCountLabel.HorizontalAlignment = HorizontalAlignment.Center;
        _moreSlicesBtn = new VxButton("+", VxButton.Kind.Plain, 3, () => ResizeLayer(1), 36f, translate: false);

        _removeLayerBtn = new VxButton("Delete layer", VxButton.Kind.Plain, 3, DeleteActiveLayer);

        int disp = Math.Clamp((int)MenuState.Cvars.GetFloat(WeaponWheelCvars.Display), 0, 3);
        _displaySegment = new VxSegment(new[] { "Icon", "Icon + Name", "Name", "Full" }, disp, idx =>
        {
            VxServers.Save(WeaponWheelCvars.Display, idx.ToString());
            _canvas.QueueRedraw();
        }, size: 16f, pad: 10f);

        var toolsRow = Vx.Row(10f,
            Vx.T("Layer:", Vx.Face.Semi, 18f, Vx.Muted),
            _layerNameEdit,
            Vx.Gap(w: 8f),
            Vx.T("Slices:", Vx.Face.Semi, 18f, Vx.Muted),
            _lessSlicesBtn,
            _sliceCountLabel,
            _moreSlicesBtn,
            _removeLayerBtn,
            Spacer(),
            _displaySegment);
        AddChild(toolsRow);

        // ---- Row 3: Interactive wheel preview (left) + Categorized assignment palette (right) ----
        float wheelSide = Vx.F(500);
        _canvas = new WheelCanvas(this)
        {
            CustomMinimumSize = new Vector2(wheelSide, wheelSide),
        };
        _slotSummary = Vx.Data("", Vx.Face.Semi, 18f, Vx.Cyan);
        _slotSummary.HorizontalAlignment = HorizontalAlignment.Center;

        var leftCol = Vx.Col(8f,
            _canvas,
            _slotSummary,
            Vx.T("Click slice to select  •  Drag to swap  •  Right-click to clear", Vx.Face.Body, 15f, Vx.Muted)
                .With(l => l.HorizontalAlignment = HorizontalAlignment.Center));
        leftCol.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;

        _paletteList = Vx.Col(3f);
        ScrollContainer paletteScroll = Vx.Scroll(_paletteList);
        paletteScroll.CustomMinimumSize = new Vector2(Vx.F(420), wheelSide + Vx.F(36));
        paletteScroll.SizeFlagsHorizontal = SizeFlags.ExpandFill;

        var rightCol = Vx.Col(8f,
            Vx.T("Assign to selected slice", Vx.Face.Display, 20f, Vx.Cyan),
            paletteScroll);
        rightCol.SizeFlagsHorizontal = SizeFlags.ExpandFill;

        AddChild(Vx.Row(20f, leftCol, rightCol));

        // ---- Row 4: Footer ----
        _doneBtn = new VxButton("Done", VxButton.Kind.Primary, 2, () =>
        {
            SaveConfig();
            MenuState.SaveUserConfig();
            _onClose();
        }, 160f);
        AddChild(Vx.Pad(Vx.Row(12f,
            _doneBtn,
            Spacer(),
            Vx.T("Tip: Scroll wheel or keys 1–4 also switch layers in-match", Vx.Face.Body, 16f, Vx.Muted)), 0f, 6f, 0f, 0f));
    }

    private static Control Spacer() => new() { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };

    private void ApplyPreset(string presetId)
    {
        _config = WeaponWheelConfig.CreatePreset(presetId);
        _activeLayer = 0;
        _selectedSlot = 0;
        VxServers.Save(WeaponWheelCvars.Preset, presetId);
        VxServers.Save(WeaponWheelCvars.Layout, "");
        RefreshAll();
    }

    private void AddLayer()
    {
        if (_config.Layers.Count >= WeaponWheelConfig.MaxLayers)
            return;
        int nextNum = _config.Layers.Count + 1;
        _config.AddLayer($"Layer {nextNum}", 8);
        _activeLayer = _config.Layers.Count - 1;
        _selectedSlot = 0;
        SaveConfig();
        RefreshAll();
    }

    private void DeleteActiveLayer()
    {
        if (_config.Layers.Count <= WeaponWheelConfig.MinLayers)
            return;
        if (!_config.RemoveLayer(_activeLayer))
            return;
        _activeLayer = Math.Clamp(_activeLayer, 0, _config.Layers.Count - 1);
        _selectedSlot = Math.Clamp(_selectedSlot, 0, _config.Layers[_activeLayer].Slots.Count - 1);
        SaveConfig();
        RefreshAll();
    }

    private void ResizeLayer(int delta)
    {
        WheelLayer layer = _config.Layers[_activeLayer];
        int target = Math.Clamp(layer.Slots.Count + delta, WeaponWheelConfig.MinSlots, WeaponWheelConfig.MaxSlots);
        if (target == layer.Slots.Count)
            return;
        layer.Resize(target);
        _selectedSlot = Math.Clamp(_selectedSlot, 0, layer.Slots.Count - 1);
        SaveConfig();
        RefreshAll();
    }

    private void AssignToSelected(WheelSlot slot)
    {
        WheelLayer layer = _config.Layers[_activeLayer];
        if (_selectedSlot < 0 || _selectedSlot >= layer.Slots.Count)
            _selectedSlot = 0;
        layer.Slots[_selectedSlot] = slot;
        SaveConfig();
        RefreshSlotSummary();
        RebuildPalette();
        _canvas.QueueRedraw();
    }

    private void SelectLayer(int layerIndex)
    {
        if (layerIndex < 0 || layerIndex >= _config.Layers.Count)
            return;
        _activeLayer = layerIndex;
        _selectedSlot = Math.Clamp(_selectedSlot, 0, _config.Layers[_activeLayer].Slots.Count - 1);
        RefreshAll();
    }

    private void SelectSlot(int slotIndex)
    {
        WheelLayer layer = _config.Layers[_activeLayer];
        if (slotIndex < 0 || slotIndex >= layer.Slots.Count)
            return;
        _selectedSlot = slotIndex;
        RefreshSlotSummary();
        RebuildPalette();
        _canvas.QueueRedraw();
    }

    private void SwapSlots(int a, int b)
    {
        if (a == b) return;
        _config.SwapSlots(_activeLayer, a, b);
        _selectedSlot = b;
        SaveConfig();
        RefreshSlotSummary();
        RebuildPalette();
        _canvas.QueueRedraw();
    }

    private void ClearSlot(int slotIndex)
    {
        WheelLayer layer = _config.Layers[_activeLayer];
        if (slotIndex < 0 || slotIndex >= layer.Slots.Count)
            return;
        layer.Slots[slotIndex] = WheelSlot.Empty;
        _selectedSlot = slotIndex;
        SaveConfig();
        RefreshSlotSummary();
        RebuildPalette();
        _canvas.QueueRedraw();
    }

    private void SaveConfig()
    {
        string detected = _config.DetectPreset();
        VxServers.Save(WeaponWheelCvars.Preset, detected);
        VxServers.Save(WeaponWheelCvars.Layout, detected == WeaponWheelConfig.PresetCustom ? _config.Serialize() : "");
    }

    private void RefreshAll()
    {
        WheelLayer layer = _config.Layers[_activeLayer];
        _selectedSlot = Math.Clamp(_selectedSlot, 0, layer.Slots.Count - 1);

        _suppressNameSignal = true;
        _layerNameEdit.Text = layer.Name;
        _suppressNameSignal = false;

        _sliceCountLabel.Text = $"{layer.Slots.Count} slices";
        _lessSlicesBtn.Disabled = layer.Slots.Count <= WeaponWheelConfig.MinSlots;
        _moreSlicesBtn.Disabled = layer.Slots.Count >= WeaponWheelConfig.MaxSlots;
        _removeLayerBtn.Disabled = _config.Layers.Count <= WeaponWheelConfig.MinLayers;

        RebuildLayerBar();
        RefreshSlotSummary();
        RebuildPalette();
        _canvas.QueueRedraw();
    }

    private void RebuildLayerBar()
    {
        foreach (Node n in _layerBar.GetChildren()) { _layerBar.RemoveChild(n); n.QueueFree(); }
        for (int i = 0; i < _config.Layers.Count; i++)
        {
            int idx = i;
            bool active = idx == _activeLayer;
            string caption = $"{idx + 1}. {_config.Layers[idx].Name}";
            var btn = new VxButton(caption, active ? VxButton.Kind.Primary : VxButton.Kind.Plain, 3,
                () => SelectLayer(idx), translate: false);
            _layerBar.AddChild(btn);
        }
        if (_config.Layers.Count < WeaponWheelConfig.MaxLayers)
        {
            _layerBar.AddChild(new VxButton("+ Layer", VxButton.Kind.Plain, 3, AddLayer, translate: false));
        }
    }

    private void RefreshSlotSummary()
    {
        WheelLayer layer = _config.Layers[_activeLayer];
        WheelSlot slot = layer.Slots[_selectedSlot];
        string desc = slot.Kind switch
        {
            WheelSlotKind.Empty => "Empty",
            WheelSlotKind.Weapon => Weapons.ByName(slot.Value)?.DisplayName ?? slot.Value,
            WheelSlotKind.Layer => $"Switch to Layer {slot.TargetLayerIndex + 1}" +
                (slot.TargetLayerIndex >= 0 && slot.TargetLayerIndex < _config.Layers.Count
                    ? $" ({_config.Layers[slot.TargetLayerIndex].Name})"
                    : ""),
            WheelSlotKind.SpecialLast => "Last Weapon",
            WheelSlotKind.SpecialBest => "Best Weapon",
            _ => "Empty",
        };
        _slotSummary.Text = $"Slice {_selectedSlot + 1} of {layer.Slots.Count}  —  {desc}";
    }

    private void RebuildPalette()
    {
        foreach (Node n in _paletteList.GetChildren()) { _paletteList.RemoveChild(n); n.QueueFree(); }

        WheelLayer currentLayer = _config.Layers[_activeLayer];
        WheelSlot currentSlot = currentLayer.Slots[_selectedSlot];

        // 1. Utility & Layer Jumps
        AddPaletteSection("Utility & Layer Switches");
        AddPaletteRow("Empty (Clear slice)", null, Vx.Muted, currentSlot.IsEmpty, false,
            () => AssignToSelected(WheelSlot.Empty));
        AddPaletteRow("Last Weapon", null, Vx.Amber, currentSlot.Kind == WheelSlotKind.SpecialLast,
            currentLayer.Slots.Any(s => s.Kind == WheelSlotKind.SpecialLast),
            () => AssignToSelected(WheelSlot.SpecialLast));
        AddPaletteRow("Best Weapon", null, Vx.Green, currentSlot.Kind == WheelSlotKind.SpecialBest,
            currentLayer.Slots.Any(s => s.Kind == WheelSlotKind.SpecialBest),
            () => AssignToSelected(WheelSlot.SpecialBest));

        for (int i = 0; i < _config.Layers.Count; i++)
        {
            if (i == _activeLayer) continue;
            int target = i;
            WheelSlot targetSlot = WheelSlot.Layer(target);
            bool onLayer = currentLayer.Slots.Any(s => s == targetSlot);
            AddPaletteRow($"→ Layer {target + 1}: {_config.Layers[target].Name}", null, Vx.Cyan,
                currentSlot == targetSlot, onLayer, () => AssignToSelected(targetSlot));
        }

        // 2. Categorized weapons (Core / Non-Core & Superweapons / Overkill)
        var core = new List<Weapon>();
        var extra = new List<Weapon>();
        var overkill = new List<Weapon>();

        foreach (Weapon w in Weapons.All)
        {
            if (w is null || string.IsNullOrEmpty(w.NetName)) continue;
            if (w.NetName.StartsWith("ok", StringComparison.OrdinalIgnoreCase))
                overkill.Add(w);
            else if (IsCoreWeapon(w))
                core.Add(w);
            else
                extra.Add(w);
        }

        core.Sort((a, b) => a.Impulse.CompareTo(b.Impulse));
        extra.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));
        overkill.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase));

        AddWeaponSection("Core Weapons", core, currentLayer, currentSlot);
        AddWeaponSection("Extra & Superweapons", extra, currentLayer, currentSlot);
        if (overkill.Count > 0)
            AddWeaponSection("Overkill Weapons", overkill, currentLayer, currentSlot);
    }

    private static bool IsCoreWeapon(Weapon w) => w.NetName is
        "blaster" or "shotgun" or "machinegun" or "mortar" or "electro"
        or "crylink" or "vortex" or "hagar" or "devastator";

    private void AddWeaponSection(string title, List<Weapon> list, WheelLayer currentLayer, WheelSlot currentSlot)
    {
        if (list.Count == 0) return;
        AddPaletteSection(title);
        foreach (Weapon w in list)
        {
            WheelSlot target = WheelSlot.Weapon(w.NetName);
            bool selected = currentSlot == target;
            bool onLayer = currentLayer.Slots.Any(s => s == target);
            string label = w.IsSuperWeapon ? $"{w.DisplayName}  ★" : w.DisplayName;
            AddPaletteRow(label, WeaponHud.Icon(w), WeaponHud.ColorOf(w), selected, onLayer,
                () => AssignToSelected(target));
        }
    }

    private void AddPaletteSection(string title)
    {
        _paletteList.AddChild(Vx.Pad(Vx.T(title, Vx.Face.Semi, 16f, Vx.Cyan), 8f, 10f, 8f, 4f));
    }

    private void AddPaletteRow(string label, Texture2D? icon, Color swatch, bool isSelected, bool onLayer, Action onPick)
    {
        var item = new VxItem(0f, 40f, x =>
        {
            x.RowBack(line: true);
            float cy = x.Size.Y * 0.5f;
            // Weapon/type accent strip on the left edge.
            x.DrawRect(new Rect2(0f, Vx.F(6), Vx.L(4), x.Size.Y - Vx.F(12)), swatch);

            float textX = Vx.F(16);
            if (icon is not null)
            {
                Vector2 ts = icon.GetSize();
                if (ts.X > 0f && ts.Y > 0f)
                {
                    float fit = Mathf.Min(Vx.F(54) / ts.X, Vx.F(28) / ts.Y);
                    Vector2 draw = ts * fit;
                    x.DrawTextureRect(icon, new Rect2(new Vector2(Vx.F(18) + (Vx.F(54) - draw.X) * 0.5f, cy - draw.Y * 0.5f).Round(), draw), false);
                }
                textX = Vx.F(82);
            }

            float badgeW = onLayer && !isSelected ? Vx.F(78) : 0f;
            x.Put(textX, cy, label, Vx.Face.Semi, 18f, null, x.Size.X - textX - badgeW - Vx.F(12));
            if (onLayer && !isSelected)
                x.Put(x.Size.X - badgeW - Vx.F(8), cy, "ON RING", Vx.Face.Semi, 14f, Vx.Muted, badgeW, 1);
        }, onPick)
        {
            Selected = isSelected,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _paletteList.AddChild(item);
    }

    // ---------------------------------------------------------------------------------- interactive wheel canvas

    private sealed partial class WheelCanvas : Control
    {
        private readonly WeaponWheelEditor _owner;
        private int _hovered = -1;
        private int _dragStart = -1;
        private Vector2 _mouseLocal;
        private bool _mouseInside;

        public WheelCanvas(WeaponWheelEditor owner)
        {
            _owner = owner;
            MouseFilter = MouseFilterEnum.Stop;
            FocusMode = FocusModeEnum.All;
        }

        public override void _Notification(int what)
        {
            if (what == NotificationMouseExit)
            {
                _mouseInside = false;
                _hovered = -1;
                QueueRedraw();
            }
            else if (what == NotificationMouseEnter)
            {
                _mouseInside = true;
            }
        }

        public override void _GuiInput(InputEvent e)
        {
            WheelLayer layer = _owner._config.Layers[_owner._activeLayer];
            Vector2 center = Size * 0.5f;
            float outerR = Mathf.Min(Size.X, Size.Y) * 0.43f;
            float innerR = outerR * 0.37f;

            switch (e)
            {
                case InputEventMouseMotion mm:
                {
                    _mouseLocal = mm.Position;
                    _mouseInside = true;
                    Vector2 d = mm.Position - center;
                    int hit = WeaponWheelMath.HitTest(d.X, d.Y, layer.Slots.Count, innerR * 0.92f, outerR * 1.12f);
                    if (hit != _hovered)
                    {
                        _hovered = hit;
                        QueueRedraw();
                    }
                    else if (_dragStart >= 0)
                    {
                        QueueRedraw();
                    }
                    break;
                }

                case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                {
                    AcceptEvent();
                    Vector2 d = mb.Position - center;
                    int hit = WeaponWheelMath.HitTest(d.X, d.Y, layer.Slots.Count, innerR * 0.92f, outerR * 1.12f);
                    if (mb.Pressed)
                    {
                        if (hit >= 0)
                        {
                            MenuSounds.Click();
                            if (mb.DoubleClick && layer.Slots[hit].Kind == WheelSlotKind.Layer)
                            {
                                _dragStart = -1;
                                _owner.SelectLayer(layer.Slots[hit].TargetLayerIndex);
                                return;
                            }
                            _dragStart = hit;
                            _owner.SelectSlot(hit);
                        }
                    }
                    else
                    {
                        if (_dragStart >= 0 && hit >= 0 && hit != _dragStart)
                        {
                            MenuSounds.Click();
                            _owner.SwapSlots(_dragStart, hit);
                        }
                        _dragStart = -1;
                        QueueRedraw();
                    }
                    break;
                }

                case InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true } rb:
                {
                    AcceptEvent();
                    Vector2 d = rb.Position - center;
                    int hit = WeaponWheelMath.HitTest(d.X, d.Y, layer.Slots.Count, innerR * 0.92f, outerR * 1.12f);
                    if (hit >= 0)
                    {
                        MenuSounds.Click();
                        _owner.ClearSlot(hit);
                    }
                    break;
                }
            }
        }

        public override void _Draw()
        {
            Vector2 center = Size * 0.5f;
            float outerR = Mathf.Min(Size.X, Size.Y) * 0.43f;
            float innerR = outerR * 0.37f;
            var display = (WeaponWheelDisplay)Math.Clamp((int)MenuState.Cvars.GetFloat(WeaponWheelCvars.Display), 0, 3);

            var rp = new WheelRenderParams
            {
                Center = center,
                OuterRadius = outerR,
                InnerRadius = innerR,
                Config = _owner._config,
                LayerIndex = _owner._activeLayer,
                HoveredSlot = _hovered,
                SelectedSlot = _owner._selectedSlot,
                DragSourceSlot = _dragStart,
                PointerOffset = _mouseInside ? _mouseLocal - center : Vector2.Zero,
                ShowPointer = _mouseInside,
                OpenProgress = 1f,
                Alpha = 1f,
                Display = display,
                UnownedStyle = WeaponWheelUnownedStyle.Full,
                ShowAmmoBar = false,
                EditorMode = true,
                ResolveState = null,
                SlotHoverAnims = null,
            };

            WeaponWheelRenderer.Draw(this, in rp);

            // Subtle drag connector line while dragging a slice onto another.
            if (_dragStart >= 0 && _mouseInside)
            {
                WheelLayer layer = _owner._config.Layers[_owner._activeLayer];
                float srcAngle = WeaponWheelMath.SlotCenterAngle(_dragStart, layer.Slots.Count);
                Vector2 srcPos = center + new Vector2(MathF.Cos(srcAngle), MathF.Sin(srcAngle)) * Mathf.Lerp(innerR, outerR, 0.52f);
                DrawLine(srcPos, _mouseLocal, Vx.A(Vx.Cyan, 0.85f), 2.5f, true);
                DrawCircle(_mouseLocal, 5f, Vx.Cyan);
            }
        }
    }
}
