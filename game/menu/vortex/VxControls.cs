using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Menu;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>
/// Anything the player can point at: draws itself through <see cref="Painter"/>, and answers a click, Enter or the
/// gamepad's A alike. Rows, tiles, tabs and buttons are all this one control with a different painter.
/// </summary>
public partial class VxItem : Control
{
    public Action<VxItem>? Painter;
    public Action? OnPress, OnDouble, OnFocus;
    public bool Disabled;
    /// <summary>Draws no frame of its own while it has the keyboard: the whole page is this one control.</summary>
    public bool Frameless;
    /// <summary>A button the painter drew inside the item, and what it does. It answers only when the press began and
    /// ended on it, so a click that made it appear never presses it.</summary>
    public Rect2 ChipBox;
    public Action? OnChip;
    private bool _over, _down, _selected, _onChip;

    public VxItem()
    {
        FocusMode = FocusModeEnum.All;
        MouseFilter = MouseFilterEnum.Stop;
        // The signal, not _GuiInput: the kinds of row that handle their own input are heard too.
        GuiInput += e =>
        {
            if (Pressable && (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } || VxKey.Is(e, VxKey.Accept)))
                MenuSounds.Click();
        };
    }

    // A plain item without an action is only a picture.
    private bool Pressable => !Disabled && (OnPress is not null || OnDouble is not null || GetType() != typeof(VxItem));

    public VxItem(float w, float h, Action<VxItem>? painter = null, Action? press = null) : this()
    {
        CustomMinimumSize = new Vector2(Vx.F(w), Vx.F(h));
        Painter = painter;
        OnPress = press;
    }

    /// <summary>The row whose contents are shown elsewhere, where the keyboard now is: marked, but quieter than Selected.</summary>
    public bool Marked { get => _marked; set { if (_marked == value) return; _marked = value; QueueRedraw(); } }
    private bool _marked;

    public bool Selected { get => _selected; set { if (_selected == value) return; _selected = value; QueueRedraw(); } }

    /// <summary>Under the pointer, or focused while the keyboard or gamepad is in use.</summary>
    public bool Hot => !Disabled && (_over || (Vx.KeyNav && HasFocus()));
    public bool Down => _down && _over;
    public Rect2 Box => new(Vector2.Zero, Size);

    public override void _Notification(int what)
    {
        switch ((long)what)
        {
            case NotificationMouseEnter: _over = true; if (Pressable) MenuSounds.Hover(); QueueRedraw(); break;
            case NotificationMouseExit: _over = _down = false; QueueRedraw(); break;
            case NotificationFocusEnter: if (Vx.KeyNav && Pressable) MenuSounds.Hover(); OnFocus?.Invoke(); QueueRedraw(); break;
            case NotificationFocusExit: QueueRedraw(); break;
            case NotificationVisibilityChanged: if (!IsVisibleInTree()) _over = _down = false; break;
        }
    }

    public override void _GuiInput(InputEvent e)
    {
        if (Disabled)
            return;
        if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } mb)
        {
            AcceptEvent();
            if (mb.Pressed)
            {
                _down = true;
                _onChip = OnChip is not null && ChipBox.HasPoint(mb.Position);
                if (mb.DoubleClick && OnDouble is not null) { _down = false; OnDouble(); return; }
            }
            else if (_down)
            {
                _down = false;
                if (_onChip) { if (ChipBox.HasPoint(mb.Position)) OnChip?.Invoke(); }
                else if (Box.HasPoint(mb.Position)) Press();
            }
            QueueRedraw();
        }
        else if (VxKey.Is(e, VxKey.Accept))
        {
            AcceptEvent();
            if (OnDouble is not null && Selected) OnDouble(); else Press();
        }
        else Key(e);
    }

    public void Press() { if (!Disabled) OnPress?.Invoke(); }
    protected virtual void Key(InputEvent e) { }
    protected virtual void Paint() => Painter?.Invoke(this);

    public override void _Draw()
    {
        _darkPick = false;
        Paint();
        if (!Frameless && Vx.KeyNav && HasFocus())
            Vx.Outline(this, Box.Grow(Vx.L(1)), Vx.White, Vx.L(2.5f));
    }

    // ---- painting shorthands ------------------------------------------------------------------------------

    private bool _darkPick;

    /// <summary>The dark ground of a picked row. From here on <see cref="Text"/> and <see cref="Dim"/> stay bright.</summary>
    public void PickedBack()
    {
        _darkPick = true;
        VxPaint.Picked(this, Box);
    }

    /// <summary>The dark ground of a picked region (such as a tile caption strip). Keeps <see cref="Text"/> and <see cref="Dim"/> bright.</summary>
    public void PickedBack(Rect2 box)
    {
        _darkPick = true;
        VxPaint.Picked(this, box);
    }

    /// <summary>A list row's background: dark with the accent when selected, a light wash under the pointer, a hairline below.</summary>
    public void RowBack(bool line = true)
    {
        if (Selected) PickedBack();
        else if (Hot) DrawRect(Box, Vx.Light(0.10f));
        else if (Marked)
        {
            DrawRect(Box, Vx.Light(0.14f));
            DrawRect(new Rect2(0f, 0f, Vx.L(4), Size.Y), Vx.Blue);
        }
        if (line && !Selected) DrawRect(new Rect2(0f, Size.Y - 1f, Size.X, 1f), Vx.Line);
    }

    /// <summary>A selected item wants dark ink, unless it lies on <see cref="PickedBack"/>: the others fill themselves light.</summary>
    private bool OnLight => Selected && !_darkPick;
    public Color Text => Disabled ? OnLight ? Vx.A(Vx.MutedInk, 0.6f) : Vx.A(Vx.Muted, 0.55f) : OnLight ? Vx.Ink : Vx.Frost;
    public Color Dim => Disabled ? OnLight ? Vx.A(Vx.MutedInk, 0.5f) : Vx.A(Vx.Muted, 0.45f) : OnLight ? Vx.MutedInk : Vx.Muted;

    public float Put(float x, float cy, string text, Vx.Face face, float size, Color? color = null, float width = -1f, int align = -1) =>
        Vx.Text(this, x, cy, text, face, size, color ?? Text, width, align);

    public void Icon(Texture2D? tex, float x, float cy, float size, Color? tint = null)
    {
        if (tex is null) return;
        float s = Vx.F(size), k = s / Mathf.Max(tex.GetWidth(), tex.GetHeight());
        var d = new Vector2(tex.GetWidth() * k, tex.GetHeight() * k);
        DrawTextureRect(tex, new Rect2(Mathf.Round(x + (s - d.X) * 0.5f), Mathf.Round(cy - d.Y * 0.5f), d), false, tint ?? Text);
    }

    public void Cover(Texture2D? tex, Rect2 r, Color? tint = null) => VxPaint.Cover(this, tex, r, tint);

    /// <summary>The square box of a check row.</summary>
    public void Tick(float x, float cy, bool on, float size = 18f)
    {
        float s = Vx.F(size);
        var r = new Rect2(x, Mathf.Round(cy - s * 0.5f), s, s);
        Color edge = OnLight ? Vx.MutedInk : Vx.A(Vx.Muted, Hot ? 1f : 0.75f);
        if (on)
        {
            DrawRect(r, Vx.Blue);
            Vx.Outline(this, r.Grow(-Vx.L(1.5f)), Vx.Ink, Vx.L(3));
            Vx.Outline(this, r, Vx.Blue, Vx.L(1.5f));
        }
        else Vx.Outline(this, r, edge, Vx.L(1.5f));
    }
}

/// <summary>
/// A short list of servers: a click picks a row, and a double click, Enter or the Join button on the picked row joins.
/// The page supplies the servers and the painting, and calls <see cref="Sync"/> when the list changed.
/// </summary>
public sealed class VxServerRows
{
    public readonly List<VxItem> Items = new();
    private readonly ServerRowSelection _pick = new();
    private readonly Func<IReadOnlyList<ServerEntry>> _servers;
    private readonly Action<string> _join;
    private readonly Action _picked;

    public VxServerRows(Func<IReadOnlyList<ServerEntry>> servers, Action<string> join, Action picked)
    {
        _servers = servers;
        _join = join;
        _picked = picked;
    }

    public bool Any => _pick.Address.Length > 0;

    private string? At(int row) => row < _servers().Count ? _servers()[row].Address : null;

    public VxItem Add(float height, Action<VxItem, ServerEntry> paint)
    {
        int row = Items.Count;
        var item = new VxItem(0f, height, x =>
        {
            x.ChipBox = default;
            if (row >= _servers().Count) return;
            Back(x);
            paint(x, _servers()[row]);
        }, () => Do(_pick.Click(At(row)))) { TooltipText = Localization.Tr("Double-click to join") };
        item.OnDouble = item.OnChip = () => Do(_pick.Activate(At(row)));
        // The arrow keys pick as they go, as they do in the full server list; the mouse picks when the click is done.
        item.OnFocus = () => { if (Vx.KeyNav) Do(_pick.Click(At(row))); };
        Items.Add(item);
        return item;
    }

    private void Do(ServerRowSelection.Answer answer)
    {
        if (answer == ServerRowSelection.Answer.Nothing) return;
        Mark();
        if (answer == ServerRowSelection.Answer.Join) _join(_pick.Address);
        else _picked();
    }

    private void Mark()
    {
        for (int i = 0; i < Items.Count; i++) Items[i].Selected = _pick.Has(At(i));
    }

    /// <summary>Show as many rows as there are servers, with the picked one still marked wherever it moved to.</summary>
    public void Sync()
    {
        var shown = new List<string>();
        for (int i = 0; i < Items.Count && At(i) is { } address; i++) shown.Add(address);
        _pick.Keep(shown);
        Mark();
        for (int i = 0; i < Items.Count; i++) { Items[i].Visible = i < shown.Count; Items[i].QueueRedraw(); }
    }

    // Like VxPaint.Picked, but the panel shows through and the row still answers to the pointer: it has a button to press.
    private static void Back(VxItem x)
    {
        if (!x.Selected) { x.RowBack(); return; }
        x.DrawRect(x.Box, Vx.A(Vx.Blue, x.Hot ? 0.34f : 0.26f));
        x.DrawRect(new Rect2(0f, 0f, Vx.L(4), x.Size.Y), Vx.Blue);
        Vx.Outline(x, x.Box, Vx.A(Vx.Blue, 0.75f), Vx.L(1.5f));
    }

    public static float JoinWidth => Vx.Width(Localization.Tr("Join"), Vx.Face.Display, 17f) + Vx.F(30);

    /// <summary>The Join button of the picked row, with its right edge at <paramref name="end"/>.</summary>
    public static void PaintJoin(VxItem x, float end)
    {
        float w = JoinWidth, cy = x.Size.Y * 0.5f;
        var b = new Rect2(end - w, Mathf.Round(cy - Vx.F(17)), w, Vx.F(34));
        x.ChipBox = b.Grow(Vx.F(4));
        Vx.Cut(x.GetCanvasItem(), b, x.Hot ? Vx.Blue.Lightened(0.18f) : Vx.Blue, Vx.F(9));
        Vx.Text(x, b.Position.X, cy, Localization.Tr("Join"), Vx.Face.Display, 17f, Vx.OnBlue, w, 0);
    }
}

/// <summary>The engine's own menu actions (arrow keys, d-pad and stick alike), named once.</summary>
public static class VxKey
{
    public static readonly StringName Up = "ui_up", Down = "ui_down", Left = "ui_left", Right = "ui_right", Accept = "ui_accept",
        PageUp = "ui_page_up", PageDown = "ui_page_down", Home = "ui_home", End = "ui_end";

    public static bool Is(InputEvent e, StringName action, bool echo = false) => e.IsAction(action) && e.IsPressed() && (echo || !e.IsEcho());
}

public static class VxPaint
{
    /// <summary>How much of the finish's accent is in a picked row's ground.</summary>
    private const float SelectedTint = 0.24f;

    /// <summary>
    /// The ground of the picked row of a list, table or popup: dark and tinted with the accent, never a bright one. Names
    /// with Quake letters are drawn by the game's own text, which outlines every letter in black, and dark ink inside that
    /// outline is a smudge.
    /// </summary>
    public static void Picked(CanvasItem on, Rect2 box)
    {
        on.DrawRect(box, new Color(Vx.Solid, 1f).Lerp(new Color(Vx.Blue, 1f), SelectedTint));
        on.DrawRect(box.Grow(-0.5f), Vx.A(Vx.Blue, 0.7f), false, 1f);
        on.DrawRect(new Rect2(box.Position, new Vector2(Vx.L(5), box.Size.Y)), Vx.Blue);
    }

    private static readonly Color TeamPink = new("ff7ad1");

    /// <summary>A team's colour on the scoreboard and in the menus.</summary>
    public static Color TeamTone(int team) => team switch
    {
        Teams.Red => Vx.Red, Teams.Blue => Vx.BlueTeam, Teams.Yellow => Vx.Amber, Teams.Pink => TeamPink, _ => Vx.Muted,
    };

    /// <summary>A team's mark. Each has a shape as well as a colour: a diamond, a circle, a triangle, a square.</summary>
    public static void TeamMark(CanvasItem on, int team, Vector2 c, float r, Color tone)
    {
        switch (team)
        {
            case Teams.Red: on.DrawColoredPolygon(new[] { c + new Vector2(0f, -r), c + new Vector2(r, 0f), c + new Vector2(0f, r), c + new Vector2(-r, 0f) }, tone); break;
            case Teams.Blue: on.DrawCircle(c, r * 0.86f, tone, true, -1f, true); break;
            case Teams.Yellow: on.DrawColoredPolygon(new[] { c + new Vector2(0f, -r), c + new Vector2(r, r * 0.8f), c + new Vector2(-r, r * 0.8f) }, tone); break;
            case Teams.Pink: on.DrawRect(new Rect2(c - new Vector2(r, r) * 0.8f, new Vector2(r, r) * 1.6f), tone); break;
        }
    }

    /// <summary>A picture cropped to fill a box.</summary>
    public static void Cover(CanvasItem on, Texture2D? tex, Rect2 r, Color? tint = null)
    {
        if (tex is null || r.Size.X <= 0f || r.Size.Y <= 0f || tex.GetWidth() == 0)
        {
            // No screenshot for this map: the emblem, faint, rather than a hole.
            on.DrawRect(r, new Color("141a22"));
            if (r.Size.Y >= Vx.F(60) && Vx.Svg("emblem", 40f) is { } e)
                on.DrawTexture(e, (r.Position + (r.Size - e.GetSize()) * 0.5f).Round(), new Color(1f, 1f, 1f, 0.16f));
            return;
        }
        Vector2 t = tex.GetSize();
        float k = Mathf.Max(r.Size.X / t.X, r.Size.Y / t.Y);
        Vector2 src = r.Size / k;
        on.DrawTextureRectRegion(tex, r, new Rect2((t - src) * 0.5f, src), tint ?? Colors.White);
    }

    /// <summary>Eight blocks that fill with the server, then the numbers: how full it is can be read without reading.</summary>
    public static void Players(CanvasItem on, float x, float cy, ServerEntry s, Color ink, float size = 20f)
    {
        float w = Vx.F(5), gap = Vx.L(2), h = Vx.F(16);
        int most = Math.Max(1, s.MaxPlayers), full = s.Humans == 0 ? 0 : Mathf.Clamp(Mathf.CeilToInt(8f * s.Humans / most), 1, 8), bots = Mathf.Clamp(Mathf.CeilToInt(8f * s.Players / most), full, 8);
        for (int i = 0; i < 8; i++)
            on.DrawRect(new Rect2(x + i * (w + gap), Mathf.Round(cy - h * 0.5f), w, h), Vx.A(ink, i < full ? 1f : i < bots ? 0.45f : 0.2f));
        Vx.Text(on, x + 8 * (w + gap) + Vx.F(8), cy, s.PlayersText, Vx.Face.Semi, size, ink);
    }

    public enum Tone { Plain, Cyan, Amber, Green, Blue }

    public static float ChipWidth(string text, float size = 17f) => Vx.Width(text, Vx.Face.Semi, size) + Vx.F(16);

    /// <summary>A small tag. Returns its width in pixels.</summary>
    public static float Chip(CanvasItem on, float x, float cy, string text, Tone tone = Tone.Plain, float size = 17f)
    {
        (Color back, Color fore) = tone switch
        {
            Tone.Cyan => (new Color(34 / 255f, 211 / 255f, 238 / 255f, 0.2f), new Color("9aeefb")),
            Tone.Amber => (new Color(1f, 192 / 255f, 70 / 255f, 0.2f), new Color("ffd68a")),
            Tone.Green => (new Color(56 / 255f, 224 / 255f, 138 / 255f, 0.18f), new Color("93f0bf")),
            Tone.Blue => (Vx.Blue, Vx.OnBlue),
            _ => (Vx.Light(0.13f), Vx.ChipText),
        };
        float w = ChipWidth(text, size), h = Vx.F(size + 8f);
        on.DrawRect(new Rect2(x, Mathf.Round(cy - h * 0.5f), w, h), back);
        Vx.Text(on, x + Vx.F(8), cy, text, Vx.Face.Semi, size, fore);
        return w;
    }

    private static readonly Dictionary<(bool OnLight, int Border, int Radius, Vx.Finish Look), StyleBoxFlat> s_keyCapBoxes = new();

    internal static void ResetCaches() => s_keyCapBoxes.Clear();

    /// <summary>A key cap, as the hint bar and the settings show one. Returns its width.</summary>
    public static float KeyCap(CanvasItem on, float x, float cy, string key, float size = 19f, bool onLight = false)
    {
        float w = Mathf.Max(Vx.F(size + 8f), Vx.Width(key, Vx.Face.Semi, size) + Vx.F(14)), h = Vx.F(size + 8f);
        int bw = (int)Vx.L(1.5f), rad = Vx.P(3);
        var boxKey = (onLight, bw, rad, Vx.Look);
        if (!s_keyCapBoxes.TryGetValue(boxKey, out StyleBoxFlat? box))
        {
            Color c = onLight ? Vx.MutedInk : Vx.Light(0.55f);
            s_keyCapBoxes[boxKey] = box = new StyleBoxFlat
            {
                DrawCenter = false, BorderColor = c, AntiAliasing = true,
                BorderWidthLeft = bw, BorderWidthRight = bw, BorderWidthTop = bw, BorderWidthBottom = bw,
                CornerRadiusTopLeft = rad, CornerRadiusTopRight = rad, CornerRadiusBottomLeft = rad, CornerRadiusBottomRight = rad,
            };
        }
        on.DrawStyleBox(box, new Rect2(x, Mathf.Round(cy - h * 0.5f), w, h));
        Vx.Text(on, x, cy, key, Vx.Face.Semi, size, onLight ? Vx.Ink : Vx.Frost, w, 0);
        return w;
    }
}

/// <summary>A push button. <see cref="Kind.Primary"/> is for the one thing a page is there to do.</summary>
public partial class VxButton : VxItem
{
    public enum Kind { Primary, Plain }

    private readonly Kind _kind;
    private readonly float _font, _cut;
    private string _text;

    /// <param name="size">1 large, 2 normal, 3 small.</param>
    public VxButton(string text, Kind kind, int size, Action press, float w = 0f, bool translate = true)
    {
        _text = translate ? Localization.Tr(text) : text;
        _kind = kind;
        (float h, _font, _cut, float pad) = size switch { 1 => (54f, 22f, 13f, 60f), 2 => (44f, 20f, 11f, 44f), _ => (33f, 18f, 9f, 28f) };
        CustomMinimumSize = new Vector2(Mathf.Max(Vx.F(w), Vx.Width(_text, Vx.Face.Display, _font) + Vx.F(pad)), Vx.F(h));
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        OnPress = press;
    }

    public string Caption { get => _text; set { if (_text == value) return; _text = value; QueueRedraw(); } }

    protected override void Paint()
    {
        bool primary = _kind == Kind.Primary;
        Color fill = primary ? Vx.Blue : Hot ? Vx.Light(0.26f) : Vx.Button;
        if (primary && Hot) fill = fill.Lightened(0.18f);
        if (Down) fill = fill.Darkened(0.15f);
        if (Disabled) fill = Vx.Light(0.07f);
        if (primary && !Disabled && Vx.Look == Vx.Finish.Aurora)
            Vx.GradientFill(this, Box, fill, Vx.Cyan);
        else if (primary && !Disabled && Vx.Look == Vx.Finish.Afterburn)
        {
            DrawRect(Box, fill);
            DrawRect(new Rect2(0f, 0f, Vx.L(6), Size.Y), Vx.Cyan);
        }
        else Vx.Cut(GetCanvasItem(), Box, fill, Vx.F(_cut));
        Color ink = Disabled ? Vx.A(Vx.Muted, 0.6f) : primary ? Vx.OnBlue : Vx.Frost;
        Put(0f, Size.Y * 0.5f, _text, Vx.Face.Display, _font, ink, Size.X, 0);
    }
}

/// <summary>A dark panel with the blue-tipped line on top, an optional heading, and a column to fill.</summary>
public partial class VxPanel : PanelContainer
{
    public VBoxContainer Body { get; }
    private readonly Label? _note;

    public VxPanel(string? title = null, string? note = null, float gap = 0f, Color? fill = null, bool accent = true, float corner = 14f, float pad = 24f)
    {
        MouseFilter = MouseFilterEnum.Stop;
        var box = new CutBox { Fill = fill ?? Vx.Pane, Accent = accent, Corner = corner };
        box.ContentMarginLeft = box.ContentMarginRight = Vx.F(pad);
        box.ContentMarginTop = Vx.F(pad > 0f ? 20f : 0f);
        box.ContentMarginBottom = Vx.F(pad > 0f ? 22f : 0f);
        AddThemeStyleboxOverride("panel", box);
        Body = Vx.Col(gap);
        AddChild(Body);
        if (title is not null)
            Body.AddChild(Heading(title, note, out _note));
    }

    public string Note { set { if (_note is not null) _note.Text = value; } }

    public static Control Heading(string title, string? note, out Label noteLabel, float size = 21f)
    {
        var line = new ColorRect { Color = Vx.Line, CustomMinimumSize = new Vector2(0f, 1f), SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ShrinkCenter, MouseFilter = MouseFilterEnum.Ignore };
        noteLabel = Vx.Data(note is null ? "" : Localization.Tr(note), Vx.Face.Medium, 18f, Vx.Muted);
        return Vx.Pad(Vx.Row(14f, Vx.T(title, Vx.Face.Display, size), line, noteLabel), 0f, 0f, 0f, 14f);
    }
}

/// <summary>A row of choices of which one is on.</summary>
public partial class VxSegment : HBoxContainer
{
    public int Index { get; private set; }
    private readonly Action<int> _changed;
    private readonly List<VxItem> _items = new();

    public VxSegment(IReadOnlyList<string> labels, int index, Action<int> changed, bool stretch = false, float size = 19f, float pad = 16f)
    {
        AddThemeConstantOverride("separation", (int)Vx.L(3));
        MouseFilter = MouseFilterEnum.Ignore;
        _changed = changed;
        Index = index;
        for (int i = 0; i < labels.Count; i++)
        {
            int at = i;
            string text = Localization.Tr(labels[i]);
            var it = new VxItem(0f, size * 2f, x =>
            {
                x.DrawRect(x.Box, x.Selected ? Vx.Look == Vx.Finish.Slipstream ? Vx.Frost : Vx.Blue : Vx.Light(x.Hot ? 0.2f : 0.09f));
                x.Put(0f, x.Size.Y * 0.5f, text, Vx.Face.Semi, size, null, x.Size.X, 0);
            }, () => Choose(at)) { Selected = i == index };
            it.CustomMinimumSize = new Vector2(Vx.Width(text, Vx.Face.Semi, size) + Vx.F(pad * 2f), Vx.F(size * 2f));
            if (stretch) it.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            _items.Add(it);
            AddChild(it);
        }
    }

    public void Show(int index)
    {
        Index = index;
        for (int i = 0; i < _items.Count; i++) _items[i].Selected = i == index;
    }

    private void Choose(int i)
    {
        if (i == Index) return;
        Show(i);
        _changed(i);
    }
}

/// <summary>A labelled tick box with an optional count at the end of the row.</summary>
public partial class VxCheck : VxItem
{
    public bool On;
    public string Count = "";
    private readonly string _text;
    private readonly Texture2D? _icon;

    public VxCheck(string text, bool on, Action<bool> changed, Texture2D? icon = null, float h = 31f, bool translate = true)
    {
        _text = translate ? Localization.Tr(text) : text;
        _icon = icon;
        On = on;
        CustomMinimumSize = new Vector2(Vx.Width(_text, Vx.Face.Semi, 19f) + Vx.F(icon is null ? 40f : 70f), Vx.F(h));
        OnPress = () => { On = !On; QueueRedraw(); changed(On); };
    }

    protected override void Paint()
    {
        float cy = Size.Y * 0.5f, x = Vx.F(30);
        Tick(0f, cy, On);
        if (_icon is not null) { Icon(_icon, x, cy, 22f, On ? Vx.Frost : Vx.Muted); x += Vx.F(30); }
        float cw = Vx.Width(Count, Vx.Face.Medium, 18f);
        Put(x, cy, _text, Vx.Face.Semi, 19f, On || Hot ? Vx.Frost : Vx.ChipText, Size.X - x - cw - Vx.F(8));
        Put(Size.X - cw, cy, Count, Vx.Face.Medium, 18f, Vx.Muted);
    }
}

/// <summary>
/// A long list drawn as rows and columns. Only the rows in view are drawn, by a painter the page supplies, so a list
/// of thousands costs the same as a list of twenty.
/// </summary>
public partial class VxTable : Control
{
    /// <param name="Width">Design units, or 0 to share what is left over.</param>
    public readonly record struct Column(string Title, float Width, int Align = -1, int SortKey = 0);

    /// <summary>Paints one cell. Every row is dark, the picked one too, so the inks are always the bright ones. A page that
    /// wants to mark the picked row's text asks <see cref="Selected"/>.</summary>
    public delegate void CellPainter(VxTable t, int row, int col, Rect2 cell);

    public Column[] Columns = Array.Empty<Column>();
    public CellPainter? Cell;
    public Action<int>? OnSelect, OnActivate, OnSort;
    public Action<int, int>? OnCellPress;               // a click on a column with an action of its own (the star)
    public int ActionColumn = -1;
    public string Empty = "";
    public int SortKey;
    public bool SortDown;
    /// <summary>A row's height in design units, when they are not all alike.</summary>
    public Func<int, float>? RowUnits;
    /// <summary>Rows that only name what follows: they cannot be picked.</summary>
    public Func<int, bool>? IsHeading;
    /// <summary>Paints a heading row across all columns.</summary>
    public Action<VxTable, int, Rect2>? Heading;
    private readonly float _rowUnits;
    private float[] _tops = { 0f };                    // where each row starts, and one more for the end of the last
    private int _count, _selected = -1, _over = -1, _overHead = -1;
    private float _scroll, _target;
    private bool _dragging;

    public VxTable(float rowUnits)
    {
        _rowUnits = rowUnits;
        FocusMode = FocusModeEnum.All;
        MouseFilter = MouseFilterEnum.Stop;
        ClipContents = true;
        SizeFlagsHorizontal = SizeFlagsVertical = SizeFlags.ExpandFill;
        SetProcess(false);
    }

    public int Count { get => _count; set { _count = value; if (_selected >= value) _selected = value - 1; Measure(); Clamp(); QueueRedraw(); } }

    private void Measure()
    {
        _tops = new float[_count + 1];
        for (int i = 0; i < _count; i++) _tops[i + 1] = _tops[i] + (RowUnits is null ? RowH : Vx.F(RowUnits(i)));
    }

    /// <summary>The row at this height down the list; past the end, the last one.</summary>
    private int RowOf(float y)
    {
        int i = Array.BinarySearch(_tops, y);
        return Math.Clamp(i >= 0 ? i : ~i - 1, 0, Math.Max(0, _count - 1));
    }

    private bool Picks(int i) => IsHeading?.Invoke(i) != true;

    /// <summary>The row to land on when moving to this one: past a heading in the same direction, or -1 at an end.</summary>
    private int Land(int to, int by)
    {
        while (to >= 0 && to < _count && !Picks(to)) to += by;
        return to >= 0 && to < _count ? to : -1;
    }
    public int Selected { get => _selected; set { _selected = value; QueueRedraw(); } }

    private float RowH => Vx.F(_rowUnits);
    private float HeadH => Columns.Length > 0 && Array.Exists(Columns, c => c.Title.Length > 0) ? Vx.F(36) : 0f;
    private float ViewH => Size.Y - HeadH;
    private float MaxScroll => Mathf.Max(0f, _tops[_count] - ViewH);
    private float BarW => Vx.F(8);

    public override void _Notification(int what)
    {
        if (what == NotificationResized) { Clamp(); QueueRedraw(); }
        else if (what == NotificationMouseExit) { _over = _overHead = -1; QueueRedraw(); }
        else if (what == NotificationFocusEnter)
        {
            if (Vx.KeyNav && _selected < 0 && Land(0, 1) is >= 0 and var start) Select(start);
            QueueRedraw();
        }
        else if (what == NotificationFocusExit) QueueRedraw();
    }

    private void Clamp()
    {
        _target = Mathf.Clamp(_target, 0f, MaxScroll);
        _scroll = Mathf.Clamp(_scroll, 0f, MaxScroll);
    }

    public void Select(int i, bool reveal = true)
    {
        if (i < 0 || i >= _count || !Picks(i)) return;
        _selected = i;
        if (reveal)
        {
            // A heading right above comes into view with its first row.
            float top = _tops[i > 0 && !Picks(i - 1) ? i - 1 : i];
            if (top < _target) ScrollTo(top);
            else if (_tops[i + 1] > _target + ViewH) ScrollTo(_tops[i + 1] - ViewH);
        }
        QueueRedraw();
        OnSelect?.Invoke(i);
    }

    private void ScrollTo(float y)
    {
        _target = Mathf.Clamp(y, 0f, MaxScroll);
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        _scroll = Mathf.Lerp(_scroll, _target, 1f - Mathf.Exp(-(float)delta * 18f));
        if (Mathf.Abs(_scroll - _target) < 0.5f) { _scroll = _target; SetProcess(false); }
        QueueRedraw();
    }

    public override void _GuiInput(InputEvent e)
    {
        switch (e)
        {
            case InputEventMouseMotion m:
                if (_dragging)
                {
                    float grip = Mathf.Max(Vx.F(40), ViewH * ViewH / Mathf.Max(1f, _tops[_count]));
                    _scroll = _target = Mathf.Clamp((m.Position.Y - HeadH - grip * 0.5f) / Mathf.Max(1f, ViewH - grip), 0f, 1f) * MaxScroll;
                    QueueRedraw();
                    return;
                }
                (int over, int head) = (RowAt(m.Position), m.Position.Y < HeadH ? ColumnAt(m.Position.X) : -1);
                if (over != _over || head != _overHead) { (_over, _overHead) = (over, head); QueueRedraw(); }
                break;
            case InputEventMouseButton { ButtonIndex: MouseButton.WheelUp, Pressed: true }: ScrollTo(_target - RowH * 3f); AcceptEvent(); break;
            case InputEventMouseButton { ButtonIndex: MouseButton.WheelDown, Pressed: true }: ScrollTo(_target + RowH * 3f); AcceptEvent(); break;
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } b:
                AcceptEvent();
                if (!b.Pressed) { _dragging = false; break; }
                if (MaxScroll > 0f && b.Position.X > Size.X - BarW * 2f && b.Position.Y > HeadH) { _dragging = true; break; }
                if (b.Position.Y < HeadH)
                {
                    int c = ColumnAt(b.Position.X);
                    if (c >= 0 && Columns[c].SortKey != 0) OnSort?.Invoke(Columns[c].SortKey);
                    break;
                }
                int row = RowAt(b.Position);
                if (row < 0 || !Picks(row)) break;
                MenuSounds.Click("select");
                if (ActionColumn >= 0 && ColumnAt(b.Position.X) == ActionColumn) { OnCellPress?.Invoke(row, ActionColumn); break; }
                Select(row, reveal: false);
                if (b.DoubleClick) OnActivate?.Invoke(row);
                break;
            default:
                int page = Mathf.Max(1, (int)(ViewH / RowH) - 1);
                int to = VxKey.Is(e, VxKey.Down, true) ? _selected + 1 : VxKey.Is(e, VxKey.Up, true) ? _selected - 1
                    : VxKey.Is(e, VxKey.PageDown, true) ? Mathf.Min(_count - 1, _selected + page) : VxKey.Is(e, VxKey.PageUp, true) ? Mathf.Max(0, _selected - page)
                    : VxKey.Is(e, VxKey.Home) ? 0 : VxKey.Is(e, VxKey.End) ? _count - 1 : int.MinValue;
                if (to != int.MinValue) to = Land(to, to < _selected || VxKey.Is(e, VxKey.End) ? -1 : 1) is >= 0 and var land ? land : -1;
                if (to == int.MinValue)
                {
                    if (VxKey.Is(e, VxKey.Accept) && _selected >= 0) { OnActivate?.Invoke(_selected); AcceptEvent(); }
                }
                // Past either end the key is left alone, so focus moves on to whatever is above or below.
                else if (to >= 0 && to < _count) { Select(to); AcceptEvent(); }
                break;
        }
    }

    private int RowAt(Vector2 p)
    {
        if (p.Y < HeadH || p.X > Size.X - BarW * 1.5f && MaxScroll > 0f) return -1;
        float y = p.Y - HeadH + _scroll;
        return _count > 0 && y >= 0f && y < _tops[_count] ? RowOf(y) : -1;
    }

    private int ColumnAt(float x)
    {
        for (int i = 0; i < Columns.Length; i++)
        {
            Rect2 c = ColumnBox(i, 0f, 1f);
            if (x >= c.Position.X && x < c.End.X) return i;
        }
        return -1;
    }

    private Rect2 ColumnBox(int col, float y, float h)
    {
        float fixedW = 0f;
        int flex = 0;
        foreach (Column c in Columns) { fixedW += Vx.F(c.Width); if (c.Width <= 0f) flex++; }
        float share = flex > 0 ? Mathf.Max(0f, Size.X - BarW * 1.5f - fixedW) / flex : 0f, x = 0f;
        for (int i = 0; i < col; i++) x += Columns[i].Width <= 0f ? share : Vx.F(Columns[i].Width);
        return new Rect2(Mathf.Round(x), y, Mathf.Round(Columns[col].Width <= 0f ? share : Vx.F(Columns[col].Width)), h);
    }

    public override void _Draw()
    {
        float headH = HeadH;
        // With the keyboard somewhere else on the page the row stays marked, but quietly: only one framed row is "here".
        bool here = !Vx.KeyNav || HasFocus();
        int first = RowOf(_scroll), last = _count == 0 ? -1 : RowOf(_scroll + ViewH);
        for (int r = first; r <= last; r++)
        {
            float y = Mathf.Round(headH + _tops[r] - _scroll), rowH = _tops[r + 1] - _tops[r];
            var box = new Rect2(0f, y, Size.X - (MaxScroll > 0f ? BarW * 1.5f : 0f), rowH);
            if (!Picks(r)) { Heading?.Invoke(this, r, box); continue; }
            bool sel = r == _selected && here;
            if (sel) VxPaint.Picked(this, box);
            else if (r == _selected)
            {
                DrawRect(box, Vx.Light(0.14f));
                DrawRect(new Rect2(box.Position, new Vector2(Vx.L(4), box.Size.Y)), Vx.Blue);
            }
            else if (r == _over) DrawRect(box, Vx.Light(0.10f));
            if (!sel) DrawRect(new Rect2(box.Position.X, box.End.Y - 1f, box.Size.X, 1f), Vx.Light(0.09f));
            for (int c = 0; c < Columns.Length; c++)
                Cell?.Invoke(this, r, c, ColumnBox(c, y, rowH));
        }
        if (_count == 0 && Empty.Length > 0)
            Vx.Text(this, 0f, headH + Vx.F(70), Empty, Vx.Face.Medium, 21f, Vx.Muted, Size.X, 0);
        if (headH > 0f)
        {
            // Rows scrolled half out of view slide under the header, which is solid.
            DrawRect(new Rect2(0f, 0f, Size.X, headH), new Color("10151c"));
            DrawRect(new Rect2(0f, headH - 1f, Size.X, 1f), Vx.Light(0.25f));
            for (int c = 0; c < Columns.Length; c++)
            {
                Column col = Columns[c];
                if (col.Title.Length == 0) continue;
                bool sorted = col.SortKey != 0 && col.SortKey == SortKey;
                Rect2 b = ColumnBox(c, 0f, headH);
                Color ink = sorted || c == _overHead && col.SortKey != 0 ? Vx.Frost : Vx.Muted;
                float pad = Vx.F(10), arrow = sorted ? Vx.F(16) : 0f;
                float w = Vx.Text(this, b.Position.X + pad, headH * 0.5f, col.Title, Vx.Face.Semi, 18f, ink, b.Size.X - pad * 2f - arrow, col.Align);
                if (!sorted) continue;
                float ax = col.Align > 0 ? b.End.X - pad - arrow * 0.4f : b.Position.X + pad + w + Vx.F(11);
                float s = Vx.F(4.5f), dy = SortDown ? 1f : -1f, ay = headH * 0.5f;
                DrawColoredPolygon(new Vector2[] { new(ax - s, ay - s * 0.6f * dy), new(ax + s, ay - s * 0.6f * dy), new(ax, ay + s * 0.8f * dy) }, Vx.Blue);
            }
        }
        if (MaxScroll > 0f)
        {
            float grip = Mathf.Max(Vx.F(40), ViewH * ViewH / _tops[_count]);
            DrawRect(new Rect2(Size.X - BarW, headH, BarW, ViewH), Vx.Light(0.06f));
            DrawRect(new Rect2(Size.X - BarW, headH + (ViewH - grip) * (_scroll / MaxScroll), BarW, grip), _dragging ? Vx.Blue : Vx.Light(0.32f));
        }
    }
}

/// <summary>A list of choices opened over the page, next to the control it belongs to.</summary>
public partial class VxPopup : Control
{
    private readonly Action _closed;

    public VxPopup(Rect2 anchor, Vector2 window, IReadOnlyList<string> labels, int selected, Action<int> pick, Action closed)
    {
        _closed = closed;
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        Theme = Vx.Theme;

        float w = anchor.Size.X, rowH = Vx.F(42);
        foreach (string s in labels) w = Mathf.Max(w, Vx.Width(s, Vx.Face.Semi, 20f) + Vx.F(60));
        float h = Mathf.Min(rowH * labels.Count, window.Y * 0.6f) + Vx.F(12);
        float y = anchor.End.Y + Vx.F(4);
        if (y + h > window.Y - Vx.F(12)) y = Mathf.Max(Vx.F(12), anchor.Position.Y - h - Vx.F(4));
        var frame = new PanelContainer { Position = new Vector2(Mathf.Clamp(anchor.End.X - w, Vx.F(12), window.X - w - Vx.F(12)), y).Round(), Size = new Vector2(w, h) };
        frame.AddThemeStyleboxOverride("panel", new CutBox { Fill = new Color("171d26"), Edge = Vx.Light(0.28f), Pad = new Vector2(Vx.F(6), Vx.F(6)) });
        VBoxContainer list = Vx.Col(0f);
        VxItem? first = null;
        for (int i = 0; i < labels.Count; i++)
        {
            int at = i;
            string text = labels[i];
            var it = new VxItem(0f, 42f, x =>
            {
                if (x.Selected) x.PickedBack(); else if (x.Hot) x.DrawRect(x.Box, Vx.Light(0.14f));
                x.Put(Vx.F(16), x.Size.Y * 0.5f, text, Vx.Face.Semi, 20f, null, x.Size.X - Vx.F(28));
            }, () => { Close(); pick(at); }) { Selected = i == selected };
            list.AddChild(it);
            if (i == selected || first is null) first = it;
        }
        frame.AddChild(Vx.Scroll(list));
        AddChild(frame);
        Ready += () => { Callable.From(() => { if (IsInstanceValid(first)) first?.GrabFocus(); }).CallDeferred(); };
    }

    public void Close() { QueueFree(); _closed(); }

    public override void _GuiInput(InputEvent e)
    {
        if (e is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right }) { AcceptEvent(); Close(); }
    }
}

public static class VxControl
{
    /// <summary>A one-line box to type in, sized for the page bar.</summary>
    public static LineEdit Search(string text, string hint, float w, Action<string>? changed)
    {
        var box = new LineEdit { Text = text, PlaceholderText = Localization.Tr(hint), CustomMinimumSize = new Vector2(Vx.F(w), Vx.F(36)), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        foreach (string state in new[] { "normal", "focus" })
        {
            var b = (CutBox)Vx.Theme.GetStylebox(state, "LineEdit").Duplicate();
            b.ContentMarginTop = b.ContentMarginBottom = Vx.F(2);
            b.Fill = Vx.Light(state == "focus" ? 0.16f : 0.09f);
            b.Under = state == "focus" ? Vx.Blue : Colors.Transparent;
            box.AddThemeStyleboxOverride(state, b);
        }
        if (changed is not null) box.TextChanged += t => changed(t.Trim());
        return box;
    }
}

public static class VxExtras
{
    /// <summary>Finish setting something up in the middle of an expression.</summary>
    public static TItem With<TItem>(this TItem it, Action<TItem> set) { set(it); return it; }
}
