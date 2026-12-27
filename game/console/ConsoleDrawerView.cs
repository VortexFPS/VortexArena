using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using VortexArena.Engine.Console;

namespace VortexArena.Game.Console;

/// <summary>
/// Draws the completion drawer: a floating list right above the input line. It only draws
/// <see cref="CompletionDrawer"/>'s state and reports clicks; the keys are the overlay's.
/// </summary>
public partial class ConsoleDrawerView : Control
{
    private const int MaxRows = 8;
    private const int MaxColumns = 112;
    private const float Pad = 6f;
    private const string Hints = "↑↓ choose   Tab insert   Enter/→ accept   Esc close";

    private Font? _font;
    private int _px;
    private float _charWidth = 8f, _rowHeight = 16f;

    private CompletionDrawer? _drawer;
    private Rect2 _area;
    private int _revision = -1;
    private int _top, _rows, _hover = -1;
    private int _nameColumns;

    /// <summary>Narrower than this, the columns beside the names no longer fit.</summary>
    public float UsefulWidth => 70f * _charWidth;

    /// <summary>A line was clicked.</summary>
    public Action<int>? Picked;

    public override void _Ready()
    {
        Visible = false;
        ClipContents = true;
        FocusMode = FocusModeEnum.None;
        MouseFilter = MouseFilterEnum.Stop;
        MouseExited += () => SetHover(-1);
    }

    public void SetFont(Font font, int px, float charWidth)
    {
        _font = font;
        _px = px;
        _charWidth = Math.Max(1f, charWidth);
        _rowHeight = MathF.Ceiling(ConsoleLook.LineHeight(font, px)) + 2f;
        _revision = -1;
    }

    /// <summary>
    /// Show what <paramref name="drawer"/> holds along the bottom of <paramref name="area"/>, the space above the
    /// input line. Does nothing while neither changed.
    /// </summary>
    public void Place(CompletionDrawer drawer, Rect2 area)
    {
        if (!drawer.IsOpen || _font is null)
        {
            if (Visible)
                Visible = false;
            return;
        }
        if (Visible && drawer.Revision == _revision && area == _area)
            return;

        int count = drawer.Suggestions.Items.Count;
        float chrome = Pad * 2f + _rowHeight * 2f + 4f;           // two footer lines and the rule above them
        int rows = Math.Min(Math.Min(MaxRows, count), (int)((area.Size.Y - chrome) / _rowHeight));
        if (rows < 1)
        {
            drawer.Close();             // no room: keys must not steer a list that cannot be seen
            Visible = false;
            return;
        }

        if (!Visible)
            _top = 0;
        (_drawer, _revision, _area, _rows) = (drawer, drawer.Revision, area, rows);
        _top = CompletionDrawer.ScrollTop(_top, drawer.Selected, count, rows);
        _nameColumns = 8;
        foreach (CompletionItem item in drawer.Suggestions.Items)
            _nameColumns = Math.Max(_nameColumns, item.Text.Length);

        Size = new Vector2(Math.Min(area.Size.X, MaxColumns * _charWidth + Pad * 2f), rows * _rowHeight + chrome);
        Position = new Vector2(area.Position.X, area.End.Y - Size.Y);
        _hover = -1;
        Visible = true;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (_drawer is not { IsOpen: true } drawer || _font is null)
            return;
        DrawRect(new Rect2(Vector2.Zero, Size), ConsoleLook.Panel);
        DrawRect(new Rect2(0.5f, 0.5f, Size.X - 1f, Size.Y - 1f), ConsoleLook.Border, filled: false);

        IReadOnlyList<CompletionItem> items = drawer.Suggestions.Items;
        int columns = (int)((Size.X - Pad * 2f) / _charWidth);
        for (int row = 0; row < _rows && _top + row < items.Count; row++)
        {
            int index = _top + row;
            float y = Pad + row * _rowHeight;
            if (index == drawer.Selected)
            {
                DrawRect(new Rect2(1f, y, Size.X - 2f, _rowHeight), ConsoleLook.Row);
                DrawRect(new Rect2(1f, y, 3f, _rowHeight), ConsoleLook.Accent);
            }
            else if (index == _hover)
            {
                DrawRect(new Rect2(1f, y, Size.X - 2f, _rowHeight), ConsoleLook.RowHover);
            }
            DrawItem(items[index], y, columns);
        }

        if (items.Count > _rows)
        {
            float track = _rows * _rowHeight, bar = Math.Max(8f, track * _rows / items.Count);
            float at = Pad + (track - bar) * _top / (items.Count - _rows);
            DrawRect(new Rect2(Size.X - 4f, at, 3f, bar), new Color(ConsoleLook.Accent, 0.5f));
        }

        float foot = Pad + _rows * _rowHeight + 2f;
        DrawRect(new Rect2(1f, foot, Size.X - 2f, 1f), new Color(ConsoleLook.Border, 0.4f));
        foot += 2f;
        string about = drawer.Current is { } current
            ? current.Description.Length > 0 ? current.Description.ReplaceLineEndings(" ") : current.Text : "";
        Put(about, 0, columns, foot, ConsoleLook.Text);
        string count = string.Create(CultureInfo.InvariantCulture,
            $"{drawer.Selected + 1:N0} of {drawer.Suggestions.Total:N0}");
        Put(count, columns - count.Length, count.Length, foot + _rowHeight, ConsoleLook.Dim);
        Put(Hints, 0, columns - count.Length - 2, foot + _rowHeight, ConsoleLook.Dim);
    }

    private void DrawItem(CompletionItem item, float y, int columns)
    {
        const int chip = 6, value = 16;
        DrawRect(new Rect2(Pad, y + 2f, _charWidth * 5f + 2f, _rowHeight - 4f), new Color(ChipColor(item.Kind), 0.22f));
        Put(item.Chip, 0, 5, y, ChipColor(item.Kind), nudge: 1f);

        int name = Math.Min(_nameColumns, Math.Max(12, columns / 2 - chip));
        DrawName(item, chip, name, y);
        int at = chip + name + 2;
        if (item.Kind != CompletionKind.Cvar)
        {
            Put(item.Description.ReplaceLineEndings(" "), at, columns - at - 1, y, ConsoleLook.Dim);
            return;
        }
        Put(item.Value.Length == 0 ? "\"\"" : item.Value, at, Math.Min(value, columns - at - 1), y,
            item.Modified ? ConsoleLook.Good : ConsoleLook.Text);
        at += value + 1;
        string standard = item.Modified ? "default " + (item.Default.Length == 0 ? "\"\"" : item.Default) : "default";
        Put(standard, at, Math.Min(value + 6, columns - at - 1), y, ConsoleLook.Dim);
        at += value + 7;
        Put(item.Flags, at, columns - at - 1, y, ConsoleLook.Dim);
    }

    /// <summary>The name, with the characters that matched picked out.</summary>
    private void DrawName(CompletionItem item, int column, int max, float y)
    {
        string name = ConsoleLook.Clip(item.Text, max);
        for (int from = 0; from < name.Length;)
        {
            bool lit = Array.IndexOf(item.Positions, from) >= 0;
            int to = from + 1;
            while (to < name.Length && Array.IndexOf(item.Positions, to) >= 0 == lit)
                to++;
            Put(name[from..to], column + from, to - from, y, lit ? ConsoleLook.Accent : ConsoleLook.Text);
            from = to;
        }
    }

    private void Put(string text, int column, int max, float y, Color color, float nudge = 0f)
    {
        text = ConsoleLook.Clip(text, max);
        if (text.Length > 0)
            DrawString(_font, new Vector2(Pad + column * _charWidth + nudge, y + ConsoleLook.Baseline(_font!, _px, _rowHeight)),
                text, HorizontalAlignment.Left, -1, _px, color);
    }

    private static Color ChipColor(CompletionKind kind) => kind switch
    {
        CompletionKind.Cvar => ConsoleLook.Accent,
        CompletionKind.Command => ConsoleLook.Good,
        CompletionKind.Alias => new Color(0.76f, 0.56f, 1f),
        CompletionKind.Map or CompletionKind.Mode => ConsoleLook.Warn,
        _ => ConsoleLook.Text,
    };

    private int RowAt(Vector2 at)
    {
        int row = (int)MathF.Floor((at.Y - Pad) / _rowHeight);
        int count = _drawer?.Suggestions.Items.Count ?? 0;
        return row >= 0 && row < _rows && _top + row < count ? _top + row : -1;
    }

    private void SetHover(int index)
    {
        if (index == _hover)
            return;
        _hover = index;
        QueueRedraw();
    }

    public override void _GuiInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseMotion motion:
                SetHover(RowAt(motion.Position));
                break;
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelUp or MouseButton.WheelDown } wheel:
                _drawer?.Scroll(wheel.ButtonIndex == MouseButton.WheelUp ? -1 : 1);
                AcceptEvent();
                break;
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } click:
                if (RowAt(click.Position) is >= 0 and var index)
                    Picked?.Invoke(index);
                AcceptEvent();
                break;
        }
    }
}
