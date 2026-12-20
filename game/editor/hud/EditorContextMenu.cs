using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vmap;
using VortexArena.Game.Vmap;

namespace VortexArena.Game.Editor.Hud;

/// <summary>
/// Control-based cascading right-click context menu for the map editor (backlog H7, overhaul plan §5,
/// mockup 3A — replaces legacy <c>EditorMenuPanel</c> per decision O6-B).
///
/// Anchors near the crosshair (or cursor in ortho/cursor mode), clamped cleanly inside the viewport.
/// Submenus cascade beside the hovered row rather than replacing the parent menu.
/// Supports mouse hover/click, fast digit keys <c>1</c>–<c>9</c> on the active column, arrow keys + Enter,
/// Backspace/RMB to close a submenu, and Esc / outside click to dismiss.
/// Event-driven with zero <c>_Process</c> overhead.
/// </summary>
public sealed partial class EditorContextMenu : Control
{
    private const float BaseMinColumnWidth = 248f;
    private const float BaseMaxColumnWidth = 360f;
    private const float BaseRowHeight = 27f;
    private const float ViewportMargin = 8f;

    private readonly List<MenuColumn> _columns = new(4);
    private readonly List<string> _savedSubmenuPath = new(4);

    private EditorContextMenuTree? _tree;
    private Vector2 _anchor;
    private float _hudScale = 1f;

    public EditorContextMenu()
    {
        Name = "EditorContextMenu";
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    }

    /// <summary>True while the context menu is open and owning cursor/keyboard input.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Live builder invoked on open and after <see cref="EditorContextMenuItem.KeepOpen"/> actions.</summary>
    public Func<EditorContextMenuTree>? ContextBuilder { get; set; }

    /// <summary>Console command sink for executing picked menu actions.</summary>
    public Action<string>? CommandSink { get; set; }

    /// <summary>Raised whenever the menu opens or closes so the host updates cursor capture.</summary>
    public event Action? StateChanged;

    /// <summary>Apply a new <c>cl_editor_hud_scale</c> factor.</summary>
    public void ApplyHudScale(float scale)
    {
        float clamped = EditorHudStyle.ClampScale(scale);
        if (MathF.Abs(_hudScale - clamped) < 0.005f)
            return;

        _hudScale = clamped;
        if (IsOpen && _tree is not null)
            RebuildInPlace(keepExistingTree: true);
    }

    /// <summary>Open the menu at <paramref name="anchor"/> (viewport pixels), building live rows via <see cref="ContextBuilder"/>.</summary>
    public void Open(Vector2 anchor)
    {
        EditorContextMenuTree? tree = ContextBuilder?.Invoke();
        if (tree is null || tree.Items.Count == 0)
            return;
        Open(anchor, tree);
    }

    /// <summary>Open the menu at <paramref name="anchor"/> using an explicit <see cref="EditorContextMenuTree"/>.</summary>
    public void Open(Vector2 anchor, EditorContextMenuTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        if (tree.Items.Count == 0)
            return;

        ClearColumns();
        _anchor = anchor;
        _tree = tree;

        IsOpen = true;
        Visible = true;
        MouseFilter = MouseFilterEnum.Stop;
        FocusMode = FocusModeEnum.All;

        MenuColumn rootCol = BuildColumn(level: 0, tree.Items, showHeader: true, tree);
        AddChild(rootCol.Panel);
        _columns.Add(rootCol);
        PositionRootColumn(rootCol);

        StateChanged?.Invoke();

        if (IsInsideTree())
            GrabFocus();
    }

    /// <summary>Close the menu and all open cascading submenus.</summary>
    public void Close()
    {
        if (!IsOpen)
            return;

        ClearColumns();
        _tree = null;
        IsOpen = false;
        Visible = false;
        MouseFilter = MouseFilterEnum.Ignore;
        if (HasFocus())
            ReleaseFocus();
        FocusMode = FocusModeEnum.None;
        StateChanged?.Invoke();
    }

    /// <summary>Toggle open/closed at <paramref name="anchor"/>.</summary>
    public void Toggle(Vector2 anchor)
    {
        if (IsOpen) Close();
        else Open(anchor);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (!IsOpen)
            return;

        if (@event is InputEventMouseButton { Pressed: true } mb)
        {
            // Clicks inside a row are handled by the row's own GuiInput; anything reaching the backdrop is outside.
            if (mb.ButtonIndex == MouseButton.Right && _columns.Count > 1)
                CloseColumnsFrom(_columns.Count - 1);
            else if (mb.ButtonIndex is MouseButton.Left or MouseButton.Right)
                Close();

            AcceptEvent();
            return;
        }

        if (@event is InputEventKey { Pressed: true, Echo: false } k)
        {
            if (HandleKeyPress(k))
                AcceptEvent();
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (!IsOpen || Console.ConsoleState.IsOpen)
            return;

        // Route keyboard navigation even if focus drifted to a child control inside the popup.
        if (@event is InputEventKey { Pressed: true, Echo: false } k)
        {
            if (HandleKeyPress(k))
                GetViewport().SetInputAsHandled();
        }
    }

    private bool HandleKeyPress(InputEventKey key)
    {
        // Leave Escape unconsumed so Shell._UnhandledKeyInput closes us cleanly on release via HandleEscape().
        if (key.Keycode == Key.Escape || key.Keycode == Key.Quoteleft)
            return false;

        if (_columns.Count == 0)
            return false;

        MenuColumn active = _columns[^1];

        switch (key.Keycode)
        {
            case Key.Up:
                MoveHighlight(active, -1);
                return true;

            case Key.Down:
                MoveHighlight(active, +1);
                return true;

            case Key.Right:
                if (active.HighlightedRowIndex >= 0 && active.HighlightedRowIndex < active.Rows.Count)
                {
                    RowView row = active.Rows[active.HighlightedRowIndex];
                    if (row.Item.Enabled && row.Item.HasChildren)
                        OpenSubmenuForRow(active, row, focusFirstChild: true);
                }
                return true;

            case Key.Left:
                if (_columns.Count > 1)
                    CloseColumnsFrom(_columns.Count - 1);
                return true;

            case Key.Backspace:
                if (_columns.Count > 1)
                    CloseColumnsFrom(_columns.Count - 1);
                else
                    Close();
                return true;

            case Key.Enter:
            case Key.KpEnter:
                if (active.HighlightedRowIndex >= 0 && active.HighlightedRowIndex < active.Rows.Count)
                    ActivateRow(active, active.Rows[active.HighlightedRowIndex], fromKeyboard: true);
                return true;
        }

        // Fast 1–9 digit selection on the active column (same muscle memory as legacy EditorMenuPanel).
        if (!key.CtrlPressed && !key.AltPressed)
        {
            int digit = DigitOf(key.Keycode);
            if (digit is >= 1 and <= 9)
            {
                for (int i = 0; i < active.Rows.Count; i++)
                {
                    RowView row = active.Rows[i];
                    if (row.Item.DigitHint == digit)
                    {
                        ActivateRow(active, row, fromKeyboard: true);
                        return true;
                    }
                }
                return true;
            }
        }

        return false;
    }

    private void MoveHighlight(MenuColumn column, int delta)
    {
        if (column.Rows.Count == 0)
            return;

        int start = column.HighlightedRowIndex;
        int next = start < 0
            ? (delta > 0 ? 0 : column.Rows.Count - 1)
            : (start + delta + column.Rows.Count) % column.Rows.Count;

        SetColumnHighlight(column, next);
    }

    private void SetColumnHighlight(MenuColumn column, int rowIndex)
    {
        if (column.HighlightedRowIndex == rowIndex)
            return;

        if (column.HighlightedRowIndex >= 0 && column.HighlightedRowIndex < column.Rows.Count)
            ApplyRowVisual(column.Rows[column.HighlightedRowIndex], highlighted: false);

        column.HighlightedRowIndex = rowIndex;

        if (rowIndex >= 0 && rowIndex < column.Rows.Count)
            ApplyRowVisual(column.Rows[rowIndex], highlighted: true);
    }

    private void OnRowMouseEntered(MenuColumn column, RowView row)
    {
        if (!IsOpen)
            return;

        SetColumnHighlight(column, row.RowIndex);

        if (row.Item.Enabled && row.Item.HasChildren)
        {
            if (column.OpenSubmenuRowIndex != row.RowIndex)
                OpenSubmenuForRow(column, row, focusFirstChild: false);
        }
        else if (column.OpenSubmenuRowIndex >= 0)
        {
            CloseColumnsFrom(column.Level + 1);
            column.OpenSubmenuRowIndex = -1;
        }
    }

    private void OnRowGuiInput(MenuColumn column, RowView row, InputEvent @event)
    {
        if (!IsOpen || @event is not InputEventMouseButton { Pressed: true } mb)
            return;

        if (mb.ButtonIndex == MouseButton.Left)
        {
            ActivateRow(column, row, fromKeyboard: false);
            row.Container.AcceptEvent();
        }
        else if (mb.ButtonIndex == MouseButton.Right)
        {
            if (_columns.Count > 1)
                CloseColumnsFrom(_columns.Count - 1);
            else
                Close();
            row.Container.AcceptEvent();
        }
    }

    private void ActivateRow(MenuColumn column, RowView row, bool fromKeyboard)
    {
        EditorContextMenuItem item = row.Item;
        if (!item.Enabled)
            return;

        SetColumnHighlight(column, row.RowIndex);

        if (item.HasChildren)
        {
            OpenSubmenuForRow(column, row, focusFirstChild: fromKeyboard);
            return;
        }

        string cmd = item.Command;
        if (item.KeepOpen)
        {
            if (!string.IsNullOrEmpty(cmd))
                CommandSink?.Invoke(cmd);
            RebuildInPlace(keepExistingTree: false);
            return;
        }

        Close();
        if (!string.IsNullOrEmpty(cmd))
            CommandSink?.Invoke(cmd);
    }

    private void OpenSubmenuForRow(MenuColumn parentCol, RowView parentRow, bool focusFirstChild)
    {
        if (parentRow.Item.Children is not { Count: > 0 } children)
            return;

        CloseColumnsFrom(parentCol.Level + 1);
        parentCol.OpenSubmenuRowIndex = parentRow.RowIndex;

        MenuColumn childCol = BuildColumn(parentCol.Level + 1, children, showHeader: false, tree: null);
        AddChild(childCol.Panel);
        _columns.Add(childCol);
        PositionChildColumn(parentCol, parentRow, childCol);

        if (focusFirstChild && childCol.Rows.Count > 0)
        {
            int firstEnabled = 0;
            for (int i = 0; i < childCol.Rows.Count; i++)
            {
                if (childCol.Rows[i].Item.Enabled)
                {
                    firstEnabled = i;
                    break;
                }
            }
            SetColumnHighlight(childCol, firstEnabled);
        }
    }

    private void RebuildInPlace(bool keepExistingTree)
    {
        // Remember which submenu labels were open so KeepOpen toggles stay right where the user clicked.
        _savedSubmenuPath.Clear();
        for (int i = 0; i < _columns.Count - 1; i++)
        {
            MenuColumn col = _columns[i];
            if (col.OpenSubmenuRowIndex >= 0 && col.OpenSubmenuRowIndex < col.Rows.Count)
                _savedSubmenuPath.Add(col.Rows[col.OpenSubmenuRowIndex].Item.Label);
            else
                break;
        }

        EditorContextMenuTree? fresh = keepExistingTree ? _tree : ContextBuilder?.Invoke();
        if (fresh is null || fresh.Items.Count == 0)
        {
            Close();
            return;
        }

        ClearColumns();
        _tree = fresh;

        MenuColumn rootCol = BuildColumn(level: 0, fresh.Items, showHeader: true, fresh);
        AddChild(rootCol.Panel);
        _columns.Add(rootCol);
        PositionRootColumn(rootCol);

        // Re-open saved cascading submenu path if still present.
        MenuColumn cur = rootCol;
        for (int depth = 0; depth < _savedSubmenuPath.Count; depth++)
        {
            string wantedLabel = _savedSubmenuPath[depth];
            RowView? match = null;
            for (int r = 0; r < cur.Rows.Count; r++)
            {
                if (cur.Rows[r].Item.HasChildren
                    && string.Equals(cur.Rows[r].Item.Label, wantedLabel, StringComparison.Ordinal))
                {
                    match = cur.Rows[r];
                    break;
                }
            }

            if (match is null)
                break;

            SetColumnHighlight(cur, match.RowIndex);
            OpenSubmenuForRow(cur, match, focusFirstChild: false);
            cur = _columns[^1];
        }
    }

    private MenuColumn BuildColumn(
        int level,
        IReadOnlyList<EditorContextMenuItem> items,
        bool showHeader,
        EditorContextMenuTree? tree)
    {
        float s = _hudScale;
        StyleBoxFlat panelBox = EditorHudStyle.MakePanelBox(s, raised: true, padH: 5f, padV: 5f);
        if (level > 0)
            panelBox.BorderColor = EditorHudPalette.WithAlpha(EditorHudPalette.Info, 0.60f);

        var panel = new PanelContainer
        {
            Name = level == 0 ? "ContextMenuRoot" : $"ContextSubmenu_{level}",
            MouseFilter = MouseFilterEnum.Stop,
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(BaseMinColumnWidth, s), 0f),
        };
        panel.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, panelBox);

        var stack = new VBoxContainer
        {
            Name = "Rows",
            MouseFilter = MouseFilterEnum.Ignore,
        };
        stack.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(2, s));
        panel.AddChild(stack);

        if (showHeader && tree is not null)
            BuildHeader(stack, tree, s);

        var column = new MenuColumn(level, panel, items);

        int rowCounter = 0;
        for (int i = 0; i < items.Count; i++)
        {
            EditorContextMenuItem item = items[i];
            if (item.IsSeparator)
            {
                var sepMargin = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
                int vPad = EditorHudStyle.Px(3, s);
                sepMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, vPad);
                sepMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, vPad);
                sepMargin.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
                stack.AddChild(sepMargin);
                continue;
            }

            RowView rowView = BuildRow(column, item, rowCounter, s);
            stack.AddChild(rowView.Container);
            column.Rows.Add(rowView);
            rowCounter++;
        }

        return column;
    }

    private static void BuildHeader(VBoxContainer stack, EditorContextMenuTree tree, float s)
    {
        var headerMargin = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
        headerMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginLeft, EditorHudStyle.Px(5, s));
        headerMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginRight, EditorHudStyle.Px(5, s));
        headerMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginTop, EditorHudStyle.Px(3, s));
        headerMargin.AddThemeConstantOverride(EditorHudStyle.PropMarginBottom, EditorHudStyle.Px(5, s));

        var headerRow = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        headerRow.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(8, s));
        headerMargin.AddChild(headerRow);

        var icon = new EditorIconRect(tree.HeaderIcon, EditorHudStyle.Px(16, s), EditorHudPalette.Accent);
        headerRow.AddChild(icon);

        var textCol = new VBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        textCol.AddThemeConstantOverride(EditorHudStyle.PropSeparation, 0);
        headerRow.AddChild(textCol);

        var title = new Label
        {
            Text = tree.Title,
            MouseFilter = MouseFilterEnum.Ignore,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        title.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s));
        title.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.Bright);
        if (EditorHudStyle.BoldFont is { } bold)
            title.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        textCol.AddChild(title);

        if (!string.IsNullOrEmpty(tree.Subtitle))
        {
            var sub = new Label
            {
                Text = tree.Subtitle,
                MouseFilter = MouseFilterEnum.Ignore,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            };
            sub.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s));
            sub.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.DimText);
            textCol.AddChild(sub);
        }

        stack.AddChild(headerMargin);
        stack.AddChild(new HSeparator { MouseFilter = MouseFilterEnum.Ignore });
    }

    private RowView BuildRow(MenuColumn column, EditorContextMenuItem item, int rowIndex, float s)
    {
        var normalBox = MakeRowBox(s, highlighted: false);
        var hoverBox = MakeRowBox(s, highlighted: true);

        var container = new PanelContainer
        {
            Name = $"Row_{rowIndex}",
            MouseFilter = MouseFilterEnum.Stop,
            MouseDefaultCursorShape = item.Enabled ? CursorShape.PointingHand : CursorShape.Arrow,
            CustomMinimumSize = new Vector2(0f, EditorHudStyle.Px(BaseRowHeight, s)),
            TooltipText = !item.Enabled && !string.IsNullOrEmpty(item.DisabledReason)
                ? item.DisabledReason
                : !string.IsNullOrEmpty(item.Command)
                    ? item.Command
                    : string.Empty,
        };
        container.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, normalBox);

        var hbox = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        hbox.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(7, s));
        container.AddChild(hbox);

        // 1. Digit hint (1–9)
        var digitLabel = new Label
        {
            Text = item.DigitHint is >= 1 and <= 9 ? item.DigitHint.ToString() : string.Empty,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CustomMinimumSize = new Vector2(EditorHudStyle.Px(14, s), 0f),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        digitLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s));
        digitLabel.AddThemeColorOverride(EditorHudStyle.PropFontColor, EditorHudPalette.FaintText);
        if (EditorHudStyle.BoldFont is { } bold)
            digitLabel.AddThemeFontOverride(EditorHudStyle.PropFont, bold);
        hbox.AddChild(digitLabel);

        // 2. Vector icon
        Color iconColor = !item.Enabled
            ? EditorHudPalette.FaintText
            : item.IsDestructive
                ? EditorHudPalette.Bad
                : item.Checked == true
                    ? EditorHudPalette.Accent
                    : item.HasChildren
                        ? EditorHudPalette.Info
                        : EditorHudPalette.Text;
        var iconRect = new EditorIconRect(item.Icon, EditorHudStyle.Px(14, s), iconColor);
        hbox.AddChild(iconRect);

        // 3. Label
        Color textColor = !item.Enabled
            ? EditorHudPalette.FaintText
            : item.IsDestructive
                ? EditorHudPalette.Bad
                : EditorHudPalette.Text;
        var label = new Label
        {
            Text = item.Label,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        label.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseBodyFontSize, s));
        label.AddThemeColorOverride(EditorHudStyle.PropFontColor, textColor);
        hbox.AddChild(label);

        // 4. Right side: detail / disabled reason, check badge, live shortcut keycap, submenu chevron
        var right = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        right.AddThemeConstantOverride(EditorHudStyle.PropSeparation, EditorHudStyle.Px(5, s));
        hbox.AddChild(right);

        string rightDetail = !item.Enabled && !string.IsNullOrEmpty(item.DisabledReason)
            ? item.DisabledReason
            : item.Detail;
        if (!string.IsNullOrEmpty(rightDetail))
        {
            var detailLabel = new Label
            {
                Text = rightDetail,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            detailLabel.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s));
            detailLabel.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                item.Enabled ? EditorHudPalette.DimText : EditorHudPalette.FaintText);
            right.AddChild(detailLabel);
        }

        if (item.Checked is { } ticked)
        {
            var checkDot = new Label
            {
                Text = ticked ? "●" : "○",
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore,
            };
            checkDot.AddThemeFontSizeOverride(EditorHudStyle.PropFontSize, EditorHudStyle.Px(EditorHudStyle.BaseKeyFontSize, s));
            checkDot.AddThemeColorOverride(
                EditorHudStyle.PropFontColor,
                ticked ? EditorHudPalette.Good : EditorHudPalette.FaintText);
            right.AddChild(checkDot);
        }

        float badgeScale = MathF.Max(EditorHudStyle.MinScale, s * 0.86f);
        if (!string.IsNullOrEmpty(item.ShortcutCommand))
        {
            string rawBind = EditorBinds.KeyLabel(item.ShortcutCommand);
            if (!EditorGlyphParser.IsUnbound(rawBind))
            {
                var cap = new EditorKeyCap { HudScale = badgeScale };
                cap.SetCommand(item.ShortcutCommand);
                right.AddChild(cap);
            }
            else if (!string.IsNullOrEmpty(item.StaticShortcut))
            {
                right.AddChild(new EditorInputCombo(item.StaticShortcut, badgeScale));
            }
        }
        else if (!string.IsNullOrEmpty(item.StaticShortcut))
        {
            right.AddChild(new EditorInputCombo(item.StaticShortcut, badgeScale));
        }

        if (item.HasChildren)
        {
            var chev = new EditorIconRect(
                EditorIconId.ChevronRight,
                EditorHudStyle.Px(12, s),
                item.Enabled ? EditorHudPalette.DimText : EditorHudPalette.FaintText);
            right.AddChild(chev);
        }

        var view = new RowView(rowIndex, item, container, label, textColor, normalBox, hoverBox);
        container.MouseEntered += () => OnRowMouseEntered(column, view);
        container.GuiInput += ev => OnRowGuiInput(column, view, ev);
        return view;
    }

    private void ApplyRowVisual(RowView row, bool highlighted)
    {
        bool lit = highlighted && row.Item.Enabled;
        row.Container.AddThemeStyleboxOverride(EditorHudStyle.PropPanel, lit ? row.HoverBox : row.NormalBox);
        row.Label.AddThemeColorOverride(
            EditorHudStyle.PropFontColor,
            lit ? (row.Item.IsDestructive ? EditorHudPalette.Bad : EditorHudPalette.Bright) : row.RestingTextColor);
    }

    private void PositionRootColumn(MenuColumn rootCol)
    {
        Vector2 viewport = ViewportSize();
        Vector2 colSize = MeasureColumnSize(rootCol.Panel);
        rootCol.Panel.Size = colSize;

        float x = _anchor.X + EditorHudStyle.Px(14, _hudScale);
        float y = _anchor.Y - EditorHudStyle.Px(16, _hudScale);

        if (x + colSize.X > viewport.X - ViewportMargin)
            x = _anchor.X - EditorHudStyle.Px(14, _hudScale) - colSize.X;

        x = Mathf.Clamp(x, ViewportMargin, MathF.Max(ViewportMargin, viewport.X - colSize.X - ViewportMargin));
        y = Mathf.Clamp(y, ViewportMargin, MathF.Max(ViewportMargin, viewport.Y - colSize.Y - ViewportMargin));
        rootCol.Panel.Position = new Vector2(x, y);
    }

    private void PositionChildColumn(MenuColumn parentCol, RowView parentRow, MenuColumn childCol)
    {
        Vector2 viewport = ViewportSize();
        Vector2 parentSize = parentCol.Panel.Size.X > 1f
            ? parentCol.Panel.Size
            : MeasureColumnSize(parentCol.Panel);
        Vector2 childSize = MeasureColumnSize(childCol.Panel);
        childCol.Panel.Size = childSize;

        float rowY = parentRow.Container.Position.Y > 0.5f || parentRow.RowIndex == 0
            ? parentCol.Panel.Position.Y + parentRow.Container.GetGlobalRect().Position.Y - parentCol.Panel.GetGlobalRect().Position.Y
            : parentCol.Panel.Position.Y + parentRow.RowIndex * EditorHudStyle.Px(BaseRowHeight + 2f, _hudScale);

        float x = parentCol.Panel.Position.X + parentSize.X - 2f;
        if (x + childSize.X > viewport.X - ViewportMargin)
            x = parentCol.Panel.Position.X - childSize.X + 2f;

        x = Mathf.Clamp(x, ViewportMargin, MathF.Max(ViewportMargin, viewport.X - childSize.X - ViewportMargin));
        float y = Mathf.Clamp(rowY - 4f, ViewportMargin, MathF.Max(ViewportMargin, viewport.Y - childSize.Y - ViewportMargin));
        childCol.Panel.Position = new Vector2(x, y);
    }

    private Vector2 MeasureColumnSize(PanelContainer panel)
    {
        Vector2 min = panel.GetCombinedMinimumSize();
        float maxW = EditorHudStyle.Px(BaseMaxColumnWidth, _hudScale);
        float minW = EditorHudStyle.Px(BaseMinColumnWidth, _hudScale);
        return new Vector2(Math.Clamp(min.X, minW, maxW), min.Y);
    }

    private Vector2 ViewportSize()
    {
        if (Size.X > 1f && Size.Y > 1f)
            return Size;
        return IsInsideTree() ? GetViewport().GetVisibleRect().Size : new Vector2(1280f, 720f);
    }

    private void CloseColumnsFrom(int firstLevelToClose)
    {
        for (int i = _columns.Count - 1; i >= firstLevelToClose; i--)
        {
            PanelContainer panel = _columns[i].Panel;
            if (panel.GetParent() == this)
                RemoveChild(panel);
            panel.QueueFree();
            _columns.RemoveAt(i);
        }
    }

    private void ClearColumns() => CloseColumnsFrom(0);

    private static StyleBoxFlat MakeRowBox(float scale, bool highlighted)
    {
        var sb = new StyleBoxFlat
        {
            BgColor = highlighted ? EditorHudPalette.WithAlpha(EditorHudPalette.Info, 0.22f) : Colors.Transparent,
            BorderColor = highlighted ? EditorHudPalette.WithAlpha(EditorHudPalette.Info, 0.65f) : Colors.Transparent,
            ContentMarginLeft = EditorHudStyle.Px(5, scale),
            ContentMarginRight = EditorHudStyle.Px(6, scale),
            ContentMarginTop = EditorHudStyle.Px(2, scale),
            ContentMarginBottom = EditorHudStyle.Px(2, scale),
            AntiAliasing = true,
        };
        sb.SetBorderWidthAll(highlighted ? 1 : 0);
        sb.SetCornerRadiusAll(EditorHudStyle.Px(3, scale));
        return sb;
    }

    private static int DigitOf(Key key) => key switch
    {
        >= Key.Key0 and <= Key.Key9 => (int)(key - Key.Key0),
        >= Key.Kp0 and <= Key.Kp9 => (int)(key - Key.Kp0),
        _ => -1,
    };

    private sealed class MenuColumn
    {
        public readonly int Level;
        public readonly PanelContainer Panel;
        public readonly IReadOnlyList<EditorContextMenuItem> Items;
        public readonly List<RowView> Rows = new();
        public int HighlightedRowIndex = -1;
        public int OpenSubmenuRowIndex = -1;

        public MenuColumn(int level, PanelContainer panel, IReadOnlyList<EditorContextMenuItem> items)
        {
            Level = level;
            Panel = panel;
            Items = items;
        }
    }

    private sealed class RowView
    {
        public readonly int RowIndex;
        public readonly EditorContextMenuItem Item;
        public readonly PanelContainer Container;
        public readonly Label Label;
        public readonly Color RestingTextColor;
        public readonly StyleBoxFlat NormalBox;
        public readonly StyleBoxFlat HoverBox;

        public RowView(
            int rowIndex,
            EditorContextMenuItem item,
            PanelContainer container,
            Label label,
            Color restingTextColor,
            StyleBoxFlat normalBox,
            StyleBoxFlat hoverBox)
        {
            RowIndex = rowIndex;
            Item = item;
            Container = container;
            Label = label;
            RestingTextColor = restingTextColor;
            NormalBox = normalBox;
            HoverBox = hoverBox;
        }
    }
}
