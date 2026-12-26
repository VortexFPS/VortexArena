using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using VortexArena.Decor;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Editor.Hud;

namespace VortexArena.Game.Decor;

/// <summary>
/// The tools of the Edit page, on the right: select, add, erase and paint, and what can be done to the selected pieces.
/// All of it is shorthand for <see cref="DecorEditSession"/>, which the mouse drives in the 3D view.
/// Event-driven like the other panels: no <c>_Process</c>, and nothing is rebuilt while nothing changed.
/// </summary>
public sealed partial class EditorDecorEditPanel : Control
{
    private const float WidthPx = 300f;

    private readonly DecorEditSession _edit;
    private readonly DecorWorkspaceState _state;

    private readonly EditorHudPanel _panel;
    private readonly HBoxContainer _tools;
    private readonly Dictionary<DecorEditTool, EditorHudButton> _toolButtons = new();
    private readonly ScrollContainer _scroll;
    private readonly VBoxContainer _content;
    private readonly List<EditorHudButton> _buttons = new();
    private readonly List<EditorHudChip> _chips = new();
    private readonly List<SliderRow> _sliders = new();
    private readonly List<(Label Label, bool Bold)> _labels = new();
    private readonly List<BoxContainer> _boxes = new();

    // No style chosen yet
    private readonly VBoxContainer _noStyleBody;

    // Select, nothing selected
    private readonly VBoxContainer _nothingBody;
    private readonly EditorHudButton _restoreRoom, _restoreAll, _dropAll;

    // Select, something selected
    private readonly VBoxContainer _pieceBody;
    private readonly Label _title, _reason;
    private readonly EditorHudChip _addedChip, _editedChip, _pinnedChip;
    private readonly VBoxContainer _poseRows;
    private readonly SliderRow _turn, _size, _brightness;
    private readonly EditorHudButton _reshape, _more, _similarRoom, _similarMap, _pin, _reset, _remove, _toBrushes;
    private readonly Label _swapLabel;
    private readonly OptionButton _swap;
    private readonly List<string> _swapIds = new();

    // Add
    private readonly VBoxContainer _addBody;
    private readonly Dictionary<string, EditorHudButton> _kitButtons = new();
    private readonly EditorHudButton _vary;
    private readonly SliderRow _addSize, _spread;

    // Erase
    private readonly VBoxContainer _eraseBody;
    private readonly SliderRow _eraseRadius;
    private readonly EditorHudButton _sameKind;

    // Paint
    private readonly VBoxContainer _paintBody;
    private readonly Dictionary<DecorMaskBrushKind, EditorHudButton> _maskButtons = new();
    private readonly SliderRow _paintRadius, _paintStrength;
    private readonly EditorHudButton _clearPaintRoom, _clearPaintAll;

    private readonly EditorHudButton _finish;

    private VmapDocument? _doc;
    private InterpretedMap? _map;
    private DecorThemePack? _theme;
    private DecorSolution? _solution;
    private float _scale = 1f;
    private bool _syncing;
    private int _builtRevision = -1, _builtRoom = -1;
    private uint _builtDecor = uint.MaxValue;
    private DecorSolution? _builtSolution;
    private string _builtSelection = "\0";

    public EditorDecorEditPanel(DecorEditSession edit, DecorWorkspaceState state)
    {
        _edit = edit;
        _state = state;
        Name = "EditorDecorEditPanel";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        _panel = new EditorHudPanel
        {
            PanelId = "decor.edit.tools",
            Name = "EditToolsPanel",
            AnchorLeft = 1f,
            AnchorRight = 1f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            GrowHorizontal = GrowDirection.Begin,
            GrowVertical = GrowDirection.Both,
        };
        _panel.ConfigureHeader("Edit decorations", EditorIconId.ToolSelect, collapsible: true, closable: false);
        _panel.SetRaised(true);
        AddChild(_panel);

        _tools = Row(_panel.Body);
        AddTool(DecorEditTool.Select, "Select", "1", "Click a decoration to move, turn, resize or remove it");
        AddTool(DecorEditTool.Add, "Add", "2", "Choose a vine, lamp or other decoration and place it");
        AddTool(DecorEditTool.Erase, "Erase", "3", "Sweep over decorations to remove them");
        AddTool(DecorEditTool.Paint, "Paint", "4", "Paint surfaces worn, or keep places clear of decorations");

        _scroll = new ScrollContainer
        {
            Name = "EditScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
        };
        _panel.Body.AddChild(_scroll);
        _content = Column(_scroll);

        // ---- No style yet ----
        _noStyleBody = Column(_content);
        Text(_noStyleBody, "Choose a style first. It decorates the whole map, and here you change what you don't like.");
        Button(_noStyleBody, "Choose a style", EditorIconId.WorkspaceDecorate, null, "Opens the style page", () => StyleRequested?.Invoke());

        // ---- Select, nothing selected ----
        _nothingBody = Column(_content);
        Text(_nothingBody, "Click a vine, lamp or any other decoration in the 3D view to change it. Drag one to move it.");
        _restoreRoom = Button(_nothingBody, "Bring back", EditorIconId.ActionUndo, null, "Brings back what was removed by hand in this room",
            () => Submit(d => DecorHandEdits.RestoreRemoved(d, _solution, _state.SelectedRoomId)));
        _restoreAll = Button(_nothingBody, "Bring back", EditorIconId.ActionUndo, null, "Brings back everything that was removed by hand",
            () => Submit(d => DecorHandEdits.RestoreRemoved(d, _solution)));
        _dropAll = Button(_nothingBody, "Drop all edits by hand", EditorIconId.ActionDelete, null,
            "Back to what the style made: removes everything you moved, removed, swapped, pinned or added. Undo brings it back",
            () => Submit(DecorHandEdits.Clear));

        // ---- Select, something selected ----
        _pieceBody = Column(_content);
        _title = Text(_pieceBody, "", bold: true);
        var chips = Row(_pieceBody);
        _addedChip = Chip(chips, "Added by you", EditorTone.Good);
        _editedChip = Chip(chips, "Edited", EditorTone.Accent);
        _pinnedChip = Chip(chips, "Pinned", EditorTone.Info);
        _poseRows = Column(_pieceBody);
        _turn = Slider(_poseRows, "Turn", -180, 180, 1, static v => Format($"{v:0}°"), v =>
        {
            float by = v - Turn(_edit.PoseOf(Last)?.Turn ?? v);
            _edit.Adjust(p => p with { Turn = p.Turn + by });
        });
        _size = Slider(_poseRows, "Size", DecorSolver.MinHandScale, DecorSolver.MaxHandScale, .05f, Percent, v =>
        {
            float by = v / MathF.Max(_edit.PoseOf(Last)?.Scale ?? v, .01f);
            _edit.Adjust(p => p with { Scale = Math.Clamp(p.Scale * by, DecorSolver.MinHandScale, DecorSolver.MaxHandScale) });
        });
        _brightness = Slider(_pieceBody, "Brightness", 0, 6, .1f, static v => Format($"{v:0.0}"), v => _edit.SetBrightness(v), whenLetGo: true);
        var shape = Row(_pieceBody);
        _reshape = Button(shape, "Another shape", EditorIconId.ModeRotate, "R", "Grows another one of the same kind in its place", () => _edit.Another());
        _more = Button(shape, "Add more", EditorIconId.ActionCopy, "Ctrl+D", "Holds another one at the mouse, ready to place", () => _edit.PlaceMoreLikeSelection());
        var similar = Row(_pieceBody);
        _similarRoom = Button(similar, "All in room", EditorIconId.ToolSelect, null, "Selects everything of this kind in the room. A double-click on a piece does the same",
            () => _edit.SelectSimilar());
        _similarMap = Button(similar, "All on map", EditorIconId.ToolSelect, null, "Selects everything of this kind on the whole map", () => _edit.SelectSimilar(wholeMap: true));
        _swapLabel = Text(_pieceBody, "Swap for");
        _swap = new OptionButton { Name = "SwapFor", FocusMode = FocusModeEnum.None, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _swap.ItemSelected += index =>
        {
            if (!_syncing && index >= 0 && index < _swapIds.Count) _edit.SwapSelection(_swapIds[(int)index]);
        };
        _pieceBody.AddChild(_swap);
        var keep = Row(_pieceBody);
        _pin = Button(keep, "Pin", EditorIconId.ActionSnap, "P", "Keeps it when you roll another seed or choose another style", () => _edit.PinSelection());
        _reset = Button(keep, "Reset", EditorIconId.ActionUndo, null, "Back to the place, size and shape it was made with", () => _edit.ResetSelection());
        _remove = Button(_pieceBody, "Remove", EditorIconId.ActionDelete, "Del", "Takes it off the map. It stays away after another seed or style", () => _edit.DeleteSelection());
        _toBrushes = Button(_pieceBody, "Turn into brushes", EditorIconId.ToolBrush, null,
            "Makes it a normal part of the map that you can edit in Fly, Blocks and Radiant. The style no longer changes it", () =>
            {
                if (_edit.PieceOf(Last) is { } piece) Submit(d => DecorWorkspaceModel.BuildMakeItMineOp(d, piece), piece.RoomId);
            });
        _reason = Text(_pieceBody, "");

        // ---- Add ----
        _addBody = Column(_content);
        foreach (var (group, kits) in DecorHandEdits.Palette)
        {
            Text(_addBody, group, bold: true);
            var flow = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
            _addBody.AddChild(flow);
            foreach (string kit in kits)
                _kitButtons[kit] = Button(flow, DecorWorkspaceModel.FormatKitIdDisplayName(kit), null, null, WhereTo(kit), () => _edit.Kit = kit, fill: false);
        }
        _addSize = Slider(_addBody, "Size", DecorSolver.MinHandScale, DecorSolver.MaxHandScale, .05f, Percent, v => _edit.AddScale = v);
        _spread = Slider(_addBody, "Spread", 0, DecorEditSession.MaxSpread, 8, static v => v < DecorEditSession.MinSpread * .5f ? "One at a time" : Format($"{v:0} u around"), v => _edit.Spread = v);
        _spread.Root.TooltipText = "Paints many at once: hold the left button and sweep over a floor or wall";
        _vary = Button(_addBody, "Vary each one", EditorIconId.ModeRotate, null, "Gives every one you place its own turn, size and shape", () => _edit.Vary = !_edit.Vary);

        // ---- Erase ----
        _eraseBody = Column(_content);
        Text(_eraseBody, "Hold the left button and sweep over decorations. Panels and mouldings stay: select those to remove them.");
        _eraseRadius = Slider(_eraseBody, "Radius", DecorEditSession.MinEraseRadius, DecorEditSession.MaxEraseRadius, 4, static v => Format($"{v:0} u"), v => _edit.EraseRadius = v);
        _sameKind = Button(_eraseBody, "Only the kind I start on", EditorIconId.ToolSelect, null, "Start on a vine and only vines are removed",
            () => _edit.EraseSameKind = !_edit.EraseSameKind);

        // ---- Paint ----
        _paintBody = Column(_content);
        Text(_paintBody, "Wear makes surfaces worn and dirty, and shows a moment after each stroke. Keep clear takes decorations away and keeps new ones out. To paint plants or rubble, use Add and raise Spread.");
        var masks = new HFlowContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _paintBody.AddChild(masks);
        foreach (var (mask, label, tip) in new[]
        {
            (DecorMaskBrushKind.Wear, "Wear", "Worn and dirty surfaces"),
            (DecorMaskBrushKind.NoDecoration, "Keep clear", "No plants, lamps or objects here, now or after a new seed"),
            (DecorMaskBrushKind.Erase, "Unpaint", "Takes paint away again"),
        })
            _maskButtons[mask] = Button(masks, label, null, null, tip, () => _edit.Mask = mask, fill: false);
        _paintRadius = Slider(_paintBody, "Radius", DecorWorkspaceModel.MinMaskRadius, DecorWorkspaceModel.MaxMaskRadius, 8, static v => Format($"{v:0} u"), v => _state.MaskBrushRadius = v);
        _paintStrength = Slider(_paintBody, "Strength", DecorWorkspaceModel.MinMaskStrength, DecorWorkspaceModel.MaxMaskStrength, .05f, Percent, v => _state.MaskBrushStrength = v);
        var clear = Row(_paintBody);
        _clearPaintRoom = Button(clear, "Clear room", EditorIconId.ActionDelete, null, "Removes all paint in the room on the left",
            () => Submit(d => DecorWorkspaceModel.BuildClearPaintedMasksOp(d, _state.SelectedRoomId), _state.SelectedRoomId));
        _clearPaintAll = Button(clear, "Clear map", EditorIconId.ActionDelete, null, "Removes all paint on the map", () => Submit(d => DecorWorkspaceModel.BuildClearPaintedMasksOp(d)));

        _finish = Button(_panel.Body, "Finish ›", EditorIconId.StatusOk, null, "Compare with the plain map, check it and play it", () => FinishRequested?.Invoke());
        ApplyChrome();
    }

    /// <summary>An op that is not a gesture of the edit session, with the room it is limited to.</summary>
    public event Action<IVmapOp, int?>? OpSubmitted;
    public event Action? StyleRequested;
    public event Action? FinishRequested;

    private string Last => _edit.Selection.Count > 0 ? _edit.Selection[^1] : "";

    public bool ContainsPoint(Vector2 screenPos) => Visible && _panel.ContainsPoint(screenPos);

    public void SetInteractive(bool interactive) => _panel.SetInteractive(interactive);

    public void ApplyHudScale(float scale)
    {
        _scale = EditorHudStyle.ClampScale(scale);
        _panel.ApplyHudScale(_scale);
        ApplyChrome();
    }

    public void RefreshChrome()
    {
        _panel.RefreshChrome();
        ApplyChrome();
    }

    public void Sync(VmapDocument? doc, InterpretedMap? map, DecorThemePack? theme, DecorSolution? solution, bool visible)
    {
        if (Visible != visible) Visible = visible;
        if (!visible) return;
        (_doc, _map, _theme, _solution) = (doc, map, theme, solution);
        uint decor = doc?.Decor.DecorVersion ?? 0;
        if (_edit.Revision == _builtRevision && decor == _builtDecor && _state.SelectedRoomId == _builtRoom && ReferenceEquals(solution, _builtSolution)) return;
        bool recipeChanged = decor != _builtDecor || _state.SelectedRoomId != _builtRoom || !ReferenceEquals(solution, _builtSolution);
        (_builtRevision, _builtDecor, _builtRoom, _builtSolution) = (_edit.Revision, decor, _state.SelectedRoomId, solution);

        _syncing = true;
        try
        {
            foreach (var (tool, button) in _toolButtons) button.IsActive = _edit.Tool == tool;
            bool styled = theme != null;
            Show(_noStyleBody, !styled);
            Show(_tools, styled);
            bool selecting = _edit.Tool == DecorEditTool.Select, any = _edit.Selection.Count > 0;
            Show(_nothingBody, styled && selecting && !any);
            Show(_pieceBody, selecting && any);
            Show(_addBody, styled && _edit.Tool == DecorEditTool.Add);
            Show(_eraseBody, styled && _edit.Tool == DecorEditTool.Erase);
            Show(_paintBody, styled && _edit.Tool == DecorEditTool.Paint);
            if (recipeChanged) ShowRecipe();
            if (_pieceBody.Visible) ShowSelection(recipeChanged);
            else _builtSelection = "\0";
            foreach (var (kit, button) in _kitButtons) button.IsActive = _edit.Kit == kit;
            _vary.IsActive = _edit.Vary;
            _addSize.Set(_edit.AddScale);
            _spread.Set(_edit.Spread);
            _eraseRadius.Set(_edit.EraseRadius);
            _sameKind.IsActive = _edit.EraseSameKind;
            foreach (var (mask, button) in _maskButtons) button.IsActive = _edit.Mask == mask;
            _paintRadius.Set(_state.MaskBrushRadius);
            _paintStrength.Set(_state.MaskBrushStrength);
            _paintStrength.Root.Visible = _edit.MaskHasStrength;
        }
        finally
        {
            _syncing = false;
        }
    }

    // What depends on the recipe, and not on where the mouse is.
    private void ShowRecipe()
    {
        var recipe = _doc?.Decor.Recipe;
        int here = recipe == null ? 0 : DecorHandEdits.CountRemoved(recipe, _state.SelectedRoomId), all = recipe == null ? 0 : DecorHandEdits.CountRemoved(recipe);
        _restoreRoom.Visible = here > 0 && here < all;
        _restoreRoom.SetLabel(Format($"Bring back {here} removed in this room"));
        _restoreAll.Visible = all > 0;
        _restoreAll.SetLabel(Format($"Bring back {all} removed"));
        _dropAll.Visible = recipe is { PieceOverrides.Count: > 0 } or { PlacedPieces.Count: > 0 };
        bool painted = recipe is { PaintedMasks.Count: > 0 };
        _clearPaintAll.Disabled = !painted;
        _clearPaintRoom.Disabled = !painted;
    }

    private void ShowSelection(bool recipeChanged)
    {
        var pose = _edit.PoseOf(Last);
        if (pose is { } p)
        {
            _turn.Set(Turn(p.Turn));
            _size.Set(p.Scale);
        }
        string selection = string.Join('\n', _edit.Selection);
        if (!recipeChanged && selection == _builtSelection) return;
        // While the style is generated again there is nothing to describe, and the old text still holds.
        if (_edit.PieceOf(Last) is not { } piece) return;
        _builtSelection = selection;

        var pieces = _edit.Selection.Select(_edit.PieceOf).OfType<DecorSolvedPiece>().ToArray();
        bool one = pieces.Length == 1, movable = pieces.Any(DecorHandEdits.IsMovable), alike = pieces.All(q => q.LayerKind == piece.LayerKind);
        bool allAdded = pieces.All(q => DecorPlacedPiece.IsPlacedId(q.PieceId));
        string name = DecorWorkspaceModel.FormatKitIdDisplayName(piece.ProfileOrModuleId);
        _title.Text = one ? name : pieces.All(q => q.ProfileOrModuleId == piece.ProfileOrModuleId)
            ? Format($"{pieces.Length} × {name}") : Format($"{pieces.Length} decorations");
        _addedChip.Visible = allAdded;
        _editedChip.Visible = !allAdded && pieces.Any(q => _edit.IsEdited(q.PieceId));
        _pinnedChip.Visible = pieces.Any(q => q.IsPinned);
        _pinnedChip.SetText(pieces.All(q => q.IsPinned) ? "Pinned" : "Some pinned");

        _poseRows.Visible = pose != null && movable;
        var lamp = pieces.LastOrDefault(q => q.LayerKind == DecorKitRuleKind.LightFixture);
        _brightness.Root.Visible = lamp != null;
        if (lamp != null) _brightness.Set(lamp.LightIntensity);
        _reshape.Visible = one && movable;
        _more.Visible = DecorHandEdits.IsMovable(piece);
        _pin.Visible = !allAdded;
        _pin.IsActive = pieces.All(q => q.IsPinned);
        _reset.Disabled = !_editedChip.Visible && !allAdded;
        _remove.SetLabel(one ? "Remove" : Format($"Remove {pieces.Length}"));
        // Brushes are solid boxes. A plant or some litter would turn into a crate that stands in the way.
        _toBrushes.Visible = one && !piece.IsSoft && piece.LayerKind != DecorKitRuleKind.FoliageCluster && !DecorKitGeometry.IsScatterProp(piece.ProfileOrModuleId);

        _swap.Clear();
        _swapIds.Clear();
        if (alike && pieces.All(q => !DecorWorkspaceModel.IsFixedShapePortalArch(q)))
        {
            if (pieces.Any(q => q.IsUserSwapped && !DecorPlacedPiece.IsPlacedId(q.PieceId))) Offer("", "What the style chose");
            foreach (string id in DecorWorkspaceModel.GetCompatibleSwapIds(piece))
                Offer(id, DecorWorkspaceModel.FormatKitIdDisplayName(id));
            _swap.Select(_swapIds.FindIndex(id => id.Equals(piece.ProfileOrModuleId, StringComparison.OrdinalIgnoreCase)));
        }
        _swap.Visible = _swapLabel.Visible = _swapIds.Count > 1;
        _reason.Text = one ? DecorWorkspaceModel.BuildPieceExplanation(piece, _theme, _map).PlainReason : "";

        void Offer(string id, string label)
        {
            _swap.AddItem(label);
            _swapIds.Add(id);
        }
    }

    private void Submit(Func<VmapDocument, IVmapOp> op, int? room = null)
    {
        if (_doc == null) return;
        _edit.Settle();
        OpSubmitted?.Invoke(op(_doc), room);
    }

    private static string WhereTo(string kit) => DecorSolver.MountOf(kit) switch
    {
        DecorMount.Wall => "Goes on walls",
        DecorMount.Ceiling => "Hangs from ceilings",
        _ => "Stands on floors",
    };

    private static float Turn(float turn) => MathF.IEEERemainder(turn, 360);
    private static string Percent(float v) => Format($"{v * 100:0} %");
    private static string Format(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // =============================================================================================
    //  Widgets
    // =============================================================================================

    private static void Show(Control control, bool visible)
    {
        if (control.Visible != visible) control.Visible = visible;
    }

    private void AddTool(DecorEditTool tool, string label, string key, string tip)
        => _toolButtons[tool] = Button(_tools, label, null, key, tip, () => _edit.Tool = tool);

    private VBoxContainer Column(Control parent)
    {
        var column = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        parent.AddChild(column);
        _boxes.Add(column);
        return column;
    }

    private HBoxContainer Row(Control parent)
    {
        var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        parent.AddChild(row);
        _boxes.Add(row);
        return row;
    }

    private Label Text(Control parent, string text, bool bold = false)
    {
        var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart, MouseFilter = MouseFilterEnum.Ignore };
        parent.AddChild(label);
        _labels.Add((label, bold));
        return label;
    }

    private EditorHudChip Chip(Control parent, string text, EditorTone tone)
    {
        var chip = new EditorHudChip(text, tone, filled: false, scale: _scale) { Visible = false };
        parent.AddChild(chip);
        _chips.Add(chip);
        return chip;
    }

    private EditorHudButton Button(Control parent, string label, EditorIconId? icon, string? key, string tip, Action pressed, bool fill = true)
    {
        var button = new EditorHudButton(label, icon, key, compact: true, scale: _scale)
        {
            TooltipText = tip,
            SizeFlagsHorizontal = fill ? SizeFlags.ExpandFill : SizeFlags.ShrinkBegin,
        };
        button.Pressed += pressed;
        parent.AddChild(button);
        _buttons.Add(button);
        return button;
    }

    private SliderRow Slider(Control parent, string title, float min, float max, float step, Func<float, string> format, Action<float> changed, bool whenLetGo = false)
    {
        var row = new SliderRow(title, min, max, step, format, changed, whenLetGo);
        parent.AddChild(row.Root);
        _sliders.Add(row);
        return row;
    }

    private void ApplyChrome()
    {
        float s = _scale, width = EditorHudStyle.Px(WidthPx, s), margin = EditorHudStyle.Px(EditorDecorRoomPanel.SideMarginPx, s);
        _panel.OffsetRight = -margin;
        _panel.OffsetLeft = -margin - width;
        _panel.OffsetTop = EditorHudStyle.Px(EditorDecorRoomPanel.TopOffsetPx, s);
        _panel.OffsetBottom = -EditorHudStyle.Px(EditorDecorRoomPanel.BottomMarginPx, s);
        _panel.CustomMinimumSize = new Vector2(width, 0);
        foreach (var box in _boxes) box.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(box is HBoxContainer ? 4 : 6, s));
        foreach (var button in _buttons) button.HudScale = s;
        foreach (var chip in _chips) chip.HudScale = s;
        foreach (var row in _sliders) row.ApplyScale(s);
        foreach (var (label, bold) in _labels)
        {
            label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, s));
            label.AddThemeColorOverride(EditorHudStyle.PropFontColor, bold ? EditorHudPalette.Bright : EditorHudPalette.DimText);
            if (bold && EditorHudStyle.BoldFont is { } font) label.AddThemeFontOverride(EditorHudStyle.PropFont, font);
        }
    }

    private sealed class SliderRow
    {
        private readonly Label _title, _value;
        private readonly HSlider _slider;
        private readonly Func<float, string> _format;
        private bool _setting, _held;

        /// <param name="whenLetGo">Report the value once, when the user lets go of the slider.</param>
        public SliderRow(string title, float min, float max, float step, Func<float, string> format, Action<float> changed, bool whenLetGo)
        {
            _format = format;
            Root = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            var top = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            Root.AddChild(top);
            _title = new Label { Text = title, SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore };
            top.AddChild(_title);
            _value = new Label { HorizontalAlignment = HorizontalAlignment.Right, MouseFilter = MouseFilterEnum.Ignore };
            top.AddChild(_value);
            _slider = new HSlider
            {
                MinValue = min,
                MaxValue = max,
                Step = step,
                // The wheel scrolls the panel.
                Scrollable = false,
                FocusMode = FocusModeEnum.None,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
            };
            _slider.ValueChanged += v =>
            {
                _value.Text = _format((float)v);
                if (!_setting && !whenLetGo) changed((float)v);
            };
            _slider.DragStarted += () => _held = true;
            _slider.DragEnded += moved =>
            {
                _held = false;
                if (moved && whenLetGo) changed((float)_slider.Value);
            };
            Root.AddChild(_slider);
        }

        public VBoxContainer Root { get; }

        public void Set(float value)
        {
            // Rounding to the slider's steps would fight the hand that holds it.
            if (_held) return;
            _setting = true;
            _slider.Value = value;
            _value.Text = _format(value);
            _setting = false;
        }

        public void ApplyScale(float scale)
        {
            int px = EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, scale);
            Root.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(1, scale));
            foreach (var label in new[] { _title, _value }) label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, px);
            _title.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Text);
            _value.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        }
    }
}

/// <summary>One line at the bottom of the 3D view with what the mouse and keys do right now, or why something does not work.</summary>
public sealed partial class EditorDecorHintBar : CenterContainer
{
    private readonly PanelContainer _pill;
    private readonly HBoxContainer _row;
    private float _scale = 1f;
    private string _built = "\0";

    public EditorDecorHintBar()
    {
        Name = "EditorDecorHintBar";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        AnchorRight = 1f;
        AnchorTop = AnchorBottom = 1f;
        GrowVertical = GrowDirection.Begin;
        _pill = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        AddChild(_pill);
        _row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _pill.AddChild(_row);
    }

    public void ApplyHudScale(float scale)
    {
        _scale = EditorHudStyle.ClampScale(scale);
        _built = "\0";
    }

    public void Sync(DecorEditSession edit, bool generating, bool onlySelect)
    {
        string text = generating ? edit.Tool == DecorEditTool.Paint && !onlySelect ? "!Working in what you painted. You can paint on" : "!Generating. You can edit in a moment"
            : edit.Hint is { } hint ? "!" + hint
            : !edit.CanEdit ? ""
            : onlySelect ? "LMB=Edit a decoration|Hold RMB=Look around"
            : edit.Tool switch
            {
                DecorEditTool.Add when edit.Kit == null => "!Choose on the right what to add",
                DecorEditTool.Add when edit.Spread > 0 => "LMB=Sweep to add many|Wheel=Spread|Ctrl+Wheel=Size|Esc=Done",
                DecorEditTool.Add => "LMB=Place, or drag for a row|Wheel=Turn|Ctrl+Wheel=Size|R=Another shape|Esc=Done",
                DecorEditTool.Erase => "LMB=Erase|Wheel=Radius|Esc=Done",
                DecorEditTool.Paint => "LMB=Paint|Wheel=Radius|Esc=Done",
                _ when edit.Selection.Count > 0 => "LMB=Drag to move|Alt+LMB=Drag a copy|Wheel=Turn|Ctrl+Wheel=Size|Del=Remove|Esc=Let go",
                _ => "LMB=Select|Ctrl+LMB=Select more|Double LMB=All of this kind|Hold RMB=Look around",
            };
        if (Visible != text.Length > 0) Visible = text.Length > 0;
        if (text == _built || text.Length == 0) return;
        _built = text;
        foreach (var child in _row.GetChildren())
        {
            _row.RemoveChild(child);
            child.QueueFree();
        }
        OffsetTop = OffsetBottom = -EditorHudStyle.Px(40, _scale);
        _pill.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, EditorHudStyle.MakePanelBox(_scale, raised: true, padH: 10, padV: 5));
        _row.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(12, _scale));
        if (text[0] == '!') { _row.AddChild(Words(text[1..], EditorHudPalette.Bright)); return; }
        foreach (string part in text.Split('|'))
        {
            string[] pair = part.Split('=');
            var group = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            group.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, _scale));
            group.AddChild(new EditorInputCombo(pair[0], _scale));
            group.AddChild(Words(pair[1], EditorHudPalette.Text));
            _row.AddChild(group);
        }
    }

    private Label Words(string text, Color color)
    {
        var label = new Label { Text = text, VerticalAlignment = VerticalAlignment.Center, MouseFilter = MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseCaptionFontSize, _scale));
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, color);
        return label;
    }
}
