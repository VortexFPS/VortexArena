using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;

namespace VortexArena.Game.Menu.Vortex;

/// <summary>One line of a settings page: what it is called, what it changes, and what it can be set to.</summary>
public sealed class VxSetting
{
    public enum Kind { Group, Choice, Slide, Toggle, Do, Key }

    public Kind Type;
    public string Label = "", Help = "";
    /// <summary>The setting's variable, then any that follow it. "!name" follows as the opposite.</summary>
    public string[] Cvars = Array.Empty<string>();
    public List<(string Label, string Value)> Options = new();
    public string On = "1", Off = "0";
    public float Min, Max, Step;
    public Func<float, string>? Format;
    /// <summary>Between the stored number and the one shown (volumes are stored as loudness, shown as decibels).</summary>
    public Func<float, float>? Show, Store;
    /// <summary>Where the value lives when it is not simply a variable.</summary>
    public Func<string>? Get;
    /// <summary>Turns what is stored into one of the options, where several stored values mean the same.</summary>
    public Func<string, string>? Read;
    public Action<string>? Set;
    /// <summary>False greys the row out: something else has to be on first.</summary>
    public Func<bool>? When;
    /// <summary>With <see cref="When"/> false the row is gone instead of grey.</summary>
    public bool Hides;
    public Action? Do;
    /// <summary>What Enter or a click opens in place of the plain list of options.</summary>
    public Action<VxSettingRow>? Open;
    /// <summary>The options are colours ("1 0.5 0" or "#ff8000"): show the one that is set.</summary>
    public bool Swatch;
    internal QcKeyBinder.Entry? Bind;
    /// <summary>Something to look at in the help panel while this row is current.</summary>
    public Func<Control?>? Sample;

    public VxSetting If(Func<bool> when) { When = when; return this; }
    public VxSetting If(string cvar) { When = () => Num(cvar) != 0f; return this; }
    /// <summary>The row is only there while this holds.</summary>
    public VxSetting OnlyIf(Func<bool> when) { Hides = true; return If(when); }
    public VxSetting See(Func<Control?> sample) { Sample = sample; return this; }
    public VxSetting Also(string cvars) { Cvars = Cvars.Concat(cvars.Split(' ')).ToArray(); return this; }

    public bool Enabled => When is null || When();
    public string Name => Cvars.Length > 0 ? Cvars[0] : "";

    public static float Num(string cvar) => MenuState.Cvars.GetFloat(CvarUi.EnsureEngine(cvar));
    public static string Str(float v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    // ---- building a page -----------------------------------------------------------------------------------

    public static VxSetting Group(string title) => new() { Type = Kind.Group, Label = title };
    public static VxSetting Choice(string label, string cvar, string help, params (string, string)[] options) => new() { Type = Kind.Choice, Label = label, Cvars = new[] { cvar }, Help = help, Options = options.ToList() };
    public static VxSetting Slide(string label, string cvar, float min, float max, float step, string help, Func<float, string>? format = null) =>
        new() { Type = Kind.Slide, Label = label, Cvars = new[] { cvar }, Min = min, Max = max, Step = step, Help = help, Format = format };
    public static VxSetting Toggle(string label, string cvar, string help, string on = "1", string off = "0") => new() { Type = Kind.Toggle, Label = label, Cvars = new[] { cvar }, Help = help, On = on, Off = off };
    public static VxSetting Button(string label, string help, Action act) => new() { Type = Kind.Do, Label = label, Help = help, Do = act };

    public static VxSetting Volume(string label, string help, params string[] cvars) => new()
    {
        Type = Kind.Slide, Label = label, Cvars = cvars, Min = -40f, Max = 0f, Step = 2f, Help = help,
        Format = v => v <= -39.9f ? Localization.Tr("Off") : v >= -0.1f ? Localization.Tr("Full") : $"{v:0} dB",
        Show = v => v <= 0f ? -40f : QcDecibelsSlider.ToDb(v, -40f),
        Store = v => v <= -40f ? 0f : QcDecibelsSlider.FromDb(v, -40f),
    };

    // ---- the value -----------------------------------------------------------------------------------------

    public string Value => Get is not null ? Get() : Name.Length == 0 ? "" : Shape(MenuState.Cvars.GetString(CvarUi.EnsureEngine(Name)) ?? "");
    private string Shape(string s) => Read is null ? s : Read(s);

    private string _from = "";
    /// <summary>It does not change the match that is running, only from this point on.</summary>
    public VxSetting From(string when) { _from = when; return this; }

    /// <summary>When the setting starts to count, if that is not at once: a few words for its line. "" for most.</summary>
    public string Takes => Elsewhere ? "Not on this server" : Rule == 0 ? "Off on this server" : Rule == 2 ? "Server keeps it on" : _from.Length > 0 ? _from : Array.IndexOf(ClientSettings.MapBuildApplyCvars, Name) >= 0 ? "Next map" : "";

    /// <summary>The match is on a stock Xonotic server, whose own program draws it and has nothing for this setting.</summary>
    public bool Elsewhere => Name.Length > 0 && MenuCommand.SettingReaches is { } reaches && !reaches(Name.TrimStart('!'));

    /// <summary>What the match's server says: 0 = off for everyone, 1 = the player's choice, 2 = on for everyone.</summary>
    private int Rule => Name.Length > 0 ? MenuCommand.ServerRule(Name) : 1;

    public string TakesHelp => Takes switch
    {
        "" => "",
        "Not on this server" => "This server runs the original Xonotic, which has no such setting. It counts again in your next match on a Vortex Arena server.",
        "Off on this server" => "This server has turned it off for everyone. Your choice counts again elsewhere.",
        "Server keeps it on" => "This server has turned it on for everyone. Your choice counts again elsewhere.",
        "Next map" => "It is built into a map when the map loads, so it shows from the next one on.",
        _ => "It counts from your next match on.",
    };

    private string? Default => Get is not null || Name.Length == 0 ? null : MenuState.Cvars.GetDefault(CvarUi.EnsureEngine(Name)) is { } d ? Shape(d) : null;

    private static float Parse(string s) => float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 0f;
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
        || float.TryParse(a.Length == 0 ? "0" : a, NumberStyles.Float, CultureInfo.InvariantCulture, out float x) && float.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out float y) && Mathf.Abs(x - y) < 0.0005f;

    public int Index => Options.FindIndex(o => Same(Value, o.Value));
    public bool IsOn => !Same(Value, Off);
    public float Amount => Show is null ? Parse(Value) : Show(Parse(Value));

    /// <summary>What a value reads as on the row.</summary>
    public string Text(string value)
    {
        switch (Type)
        {
            case Kind.Toggle: return Localization.Tr(Same(value, Off) ? "Off" : "On");
            case Kind.Do: return value;
            case Kind.Choice:
                foreach ((string label, string v) in Options) if (Same(value, v)) return Localization.Tr(label);
                return Swatch || value.Length is 0 or > 14 ? Localization.Tr("Custom") : value;
            case Kind.Slide:
                float n = Parse(value);
                if (Show is not null) n = Show(n);
                return Format is not null ? Format(n) : n.ToString(Step >= 1f ? "0" : Step >= 0.1f ? "0.0" : "0.00", CultureInfo.InvariantCulture);
        }
        return "";
    }

    public string DefaultText => Default is { } d && Type is not (Kind.Do or Kind.Key) ? $"{Localization.Tr("Default")} {Text(d)}" : "";

    public void Write(string value)
    {
        if (Set is not null) { Set(value); return; }
        var c = MenuState.Cvars;
        foreach (string cvar in Cvars)
        {
            bool opposite = cvar.StartsWith('!');
            string name = CvarUi.EnsureEngine(opposite ? cvar[1..] : cvar);
            c.Set(name, opposite ? Same(value, "0") ? "1" : "0" : value);
            c.MarkArchived(name);
        }
    }

    public void Write(float shown) => Write(Str(Store is null ? shown : Store(shown)));

    /// <summary>One step down or up.</summary>
    public void Nudge(int by)
    {
        switch (Type)
        {
            case Kind.Toggle: Write(by < 0 ? Off : On); break;
            case Kind.Choice when Options.Count > 0:
                int at = Index;
                Write(Options[at < 0 ? 0 : Math.Clamp(at + by, 0, Options.Count - 1)].Value);
                break;
            case Kind.Slide: Write(Mathf.Clamp(Mathf.Round((Amount - Min) / Step + by) * Step + Min, Min, Max)); break;
        }
    }

    /// <summary>It has a default, and is not at it.</summary>
    public bool Altered => CanReset && Type != Kind.Key && Default is { } d && !Same(Value, d);
    public bool CanReset => Type == Kind.Key || Default is not null && Type is not Kind.Do;
    public void Reset() { if (Default is { } d) Write(d); }
}

/// <summary>A settings line on screen: a name at the left, and at the right the control for its kind.</summary>
public partial class VxSettingRow : VxItem
{
    public VxSetting It { get; }
    private readonly VortexMenu _host;
    private readonly Action<VxSettingRow> _current;
    private readonly Action _changed;
    private readonly float _left, _right, _wide, _font;
    private readonly string _label;
    private bool _drag, _waiting;
    private int _side;

    /// <param name="wide">Room for the control, in design units.</param>
    public VxSettingRow(VortexMenu host, VxSetting it, Action<VxSettingRow> current, Action changed, float left = 48f, float right = 28f, float wide = 400f, float h = 50f, float font = 19f)
    {
        (It, _host, _current, _changed, _left, _right, _wide, _font) = (it, host, current, changed, left, right, wide, font);
        _label = Localization.Tr(it.Label);
        CustomMinimumSize = new Vector2(0f, Vx.F(h));
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        OnFocus = () => _current(this);
        Disabled = !it.Enabled;
        Visible = !it.Hides || it.Enabled;
        if (it.Type == VxSetting.Kind.Key) _label = KeyLabel(it.Bind!);
    }

    public void Refresh()
    {
        Disabled = !It.Enabled;
        Visible = !It.Hides || It.Enabled;
        QueueRedraw();
    }

    public override void _Notification(int what)
    {
        base._Notification(what);
        // Pointing at a row makes it the current one, so the arrow keys and the help panel follow the mouse. The list
        // must not scroll for it, or a row half out of view would drag the list along under the pointer.
        if (what != NotificationMouseEnter || HasFocus() || QcKeyBinder.AnyGrabbing) return;
        Node? up = GetParent();
        while (up is not null and not ScrollContainer) up = up.GetParent();
        if (up is ScrollContainer s) { s.FollowFocus = false; GrabFocus(); s.FollowFocus = true; } else GrabFocus();
    }

    // ------------------------------------------------------------------------------------------------- input

    private float ControlX => Size.X - Vx.F(_right + _wide);
    private float ControlEnd => Size.X - Vx.F(_right);
    private const int Blocks = 20;
    private float BlockW => Vx.F((Mathf.Min(_wide - 100f, 297f) - 57f) / Blocks);
    private float BlockGap => Vx.F(3);
    private float BlocksW => Blocks * BlockW + (Blocks - 1) * BlockGap;
    private float ToggleW => Vx.F(115);

    public override void _GuiInput(InputEvent e)
    {
        if (Disabled)
        {
            if (VxKey.Is(e, VxKey.Left, true) || VxKey.Is(e, VxKey.Right, true)) AcceptEvent();
            return;
        }
        switch (e)
        {
            case InputEventMouseMotion m:
                if (_drag) SlideTo(m.Position.X);
                int side = It.Type == VxSetting.Kind.Choice && m.Position.X >= ControlX ? m.Position.X < ControlX + Vx.F(50) ? -1 : m.Position.X > ControlEnd - Vx.F(50) ? 1 : 0 : 0;
                if (side != _side) { _side = side; QueueRedraw(); }
                return;
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } b:
                AcceptEvent();
                if (!b.Pressed) { _drag = false; return; }
                Click(b.Position.X);
                return;
            case InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true } when It.Type == VxSetting.Kind.Key: AcceptEvent(); Unbind(); return;
        }
        if (VxKey.Is(e, VxKey.Accept))
        {
            AcceptEvent();
            switch (It.Type)
            {
                case VxSetting.Kind.Toggle: Turn(It.IsOn ? -1 : 1); break;
                case VxSetting.Kind.Choice: Choose(); break;
                case VxSetting.Kind.Do: if (It.Open is not null) It.Open(this); else It.Do?.Invoke(); break;
                case VxSetting.Kind.Key: Wait(); break;
            }
        }
        else if (It.Type is VxSetting.Kind.Toggle or VxSetting.Kind.Choice or VxSetting.Kind.Slide && (VxKey.Is(e, VxKey.Left, true) || VxKey.Is(e, VxKey.Right, true)))
        {
            AcceptEvent();
            Turn(e.IsAction(VxKey.Left) ? -1 : 1);
        }
        // Nothing to turn on these, and the arrows must not wander off to the search box.
        else if (VxKey.Is(e, VxKey.Left, true) || VxKey.Is(e, VxKey.Right, true)) AcceptEvent();
    }

    private void Click(float x)
    {
        switch (It.Type)
        {
            case VxSetting.Kind.Do: if (It.Open is not null) It.Open(this); else It.Do?.Invoke(); break;
            case VxSetting.Kind.Key: Wait(); break;
            case VxSetting.Kind.Toggle when x >= ControlEnd - ToggleW: Turn(x < ControlEnd - ToggleW * 0.5f ? -1 : 1); break;
            case VxSetting.Kind.Slide when x >= ControlX - Vx.F(8) && x <= ControlX + BlocksW + Vx.F(8): _drag = true; SlideTo(x); break;
            case VxSetting.Kind.Choice when x >= ControlX:
                if (x < ControlX + Vx.F(50)) Turn(-1); else if (x > ControlEnd - Vx.F(50)) Turn(1); else Choose();
                break;
        }
    }

    private void SlideTo(float x)
    {
        float t = Mathf.Clamp((x - ControlX) / BlocksW, 0f, 1f), v = Mathf.Round(t * (It.Max - It.Min) / It.Step) * It.Step + It.Min;
        if (Mathf.Abs(v - It.Amount) < It.Step * 0.25f) return;
        It.Write(Mathf.Clamp(v, It.Min, It.Max));
        Told();
    }

    private void Turn(int by) { It.Nudge(by); Told(); }

    /// <summary>The value was changed from outside the row (a picker it opened).</summary>
    public void Changed() => Told();

    private void Choose()
    {
        if (It.Open is not null) { It.Open(this); return; }
        if (It.Options.Count == 0) return;
        if (It.Options.Count < 4) { It.Write(It.Options[(It.Index + 1) % It.Options.Count].Value); Told(); return; }
        _host.Pick(this, It.Options.Select(o => Localization.Tr(o.Label)).ToArray(), It.Index, i => { It.Write(It.Options[i].Value); Told(); });
    }

    private void Told() { QueueRedraw(); _changed(); }

    public void Reset()
    {
        if (Disabled) return;
        if (It.Type == VxSetting.Kind.Key) Unbind(); else It.Reset();
        Told();
    }

    // -------------------------------------------------------------------------------------------------- keys

    private static string KeyLabel(QcKeyBinder.Entry e)
    {
        if (!e.Descr.StartsWith('$')) return char.ToUpperInvariant(e.Descr[0]) + e.Descr[1..];
        string own = MenuState.Cvars.GetString(e.Descr[1..] + "_description");
        return own.Length > 0 ? own : $"{Localization.Tr("Custom command")} {e.Descr["$userbind".Length..]}";
    }

    private void Wait()
    {
        _waiting = QcKeyBinder.AnyGrabbing = true;
        Told();
    }

    private void Unbind() { QcKeyBinder.ClearFunction(It.Bind!.Func); Told(); }

    public override void _Input(InputEvent e)
    {
        if (!_waiting) return;
        if (e is not (InputEventKey { Pressed: true, Echo: false } or InputEventMouseButton { Pressed: true })
            && !(VortexArena.Game.Console.PadInput.KeyOf(e, out bool down) is not null && down)) return;
        GetViewport().SetInputAsHandled();
        if (e is InputEventKey { Keycode: Godot.Key.Capslock or Godot.Key.Numlock }) return;
        _waiting = QcKeyBinder.AnyGrabbing = false;
        // Escape gives up, and so does the gamepad's menu button, which opens the menu in a match and has to keep doing that.
        if (e is not (InputEventKey { Keycode: Godot.Key.Escape } or InputEventJoypadButton { ButtonIndex: JoyButton.Start }) && VortexArena.Game.Console.BindInput.EventKey(e) is { } key) QcKeyBinder.BindFunction(It.Bind!.Func, key);
        Told();
    }

    public override void _ExitTree() { if (_waiting) _waiting = QcKeyBinder.AnyGrabbing = false; }

    // ---------------------------------------------------------------------------------------------- painting

    public override void _Draw() => Paint();

    protected override void Paint()
    {
        if (Selected)
        {
            DrawRect(Box, Vx.Look == Vx.Finish.Afterburn ? Vx.Cyan : Vx.Frost);
            DrawRect(new Rect2(0f, 0f, Vx.L(5), Size.Y), Vx.Blue);
        }
        else DrawRect(new Rect2(0f, Size.Y - 1f, Size.X, 1f), Vx.Line);
        float cy = Size.Y * 0.5f, x = ControlX, end = ControlEnd;
        // A small mark on every line that is not as it came.
        if (It.Altered && _left >= 24f) DrawRect(new Rect2(Vx.F(_left - 18f), Mathf.Round(cy - Vx.F(4)), Vx.F(8), Vx.F(8)), Vx.Blue);
        float room = x - Vx.F(_left + 14f);
        if (It.Takes is { Length: > 0 } takes)
        {
            takes = Localization.Tr(takes);
            float tw = Vx.Width(takes, Vx.Face.Body, 16f);
            Put(x - Vx.F(22) - tw, cy, takes, Vx.Face.Body, 16f, Dim, tw + 2f);
            room -= tw + Vx.F(20);
        }
        Put(Vx.F(_left), cy, _label, Vx.Face.Body, _font, null, room);
        switch (It.Type)
        {
            case VxSetting.Kind.Choice:
                Color faint = Vx.A(Text, 0.3f);
                int at = It.Index;
                Vx.Chevron(this, new Vector2(x + Vx.F(8), cy), 9f, -1, at == 0 ? faint : _side < 0 && !Selected ? Vx.Blue : Text);
                Vx.Chevron(this, new Vector2(end - Vx.F(8), cy), 9f, 1, at == It.Options.Count - 1 ? faint : _side > 0 && !Selected ? Vx.Blue : Text);
                string shown = It.Text(It.Value);
                Put(x + Vx.F(26), cy, shown, Vx.Face.Semi, 21f, null, end - x - Vx.F(52), 0);
                if (It.Swatch)
                {
                    float tw = Mathf.Min(Vx.Width(shown, Vx.Face.Semi, 21f), end - x - Vx.F(100)), s = Vx.F(20);
                    var sw = new Rect2(Mathf.Round((x + end - tw) * 0.5f - s - Vx.F(12)), Mathf.Round(cy - s * 0.5f), s, s);
                    if (TryParseSwatchColor(It.Value, out Color swatchColor))
                        DrawRect(sw, swatchColor);
                    Vx.Outline(this, sw, Vx.A(Text, 0.6f), Vx.L(1f));
                }
                break;
            case VxSetting.Kind.Slide:
                VxBlocks.Paint(this, x, cy, BlockW, BlockGap, (It.Amount - It.Min) / (It.Max - It.Min), Selected || Disabled ? Text : Vx.Blue);
                Put(x + BlocksW + Vx.F(4), cy, It.Text(It.Value), Vx.Face.Semi, 21f, null, end - x - BlocksW - Vx.F(4), 1);
                break;
            case VxSetting.Kind.Toggle:
                float h = Vx.F(34), w = ToggleW;
                var r = new Rect2(end - w, Mathf.Round(cy - h * 0.5f), w, h);
                bool on = It.IsOn;
                float half = Mathf.Round(w * 0.5f);
                var live = new Rect2(on ? r.Position.X + half : r.Position.X, r.Position.Y, on ? w - half : half, h);
                DrawRect(live, Disabled ? Vx.A(Vx.Blue, 0.35f) : Vx.Blue);
                Vx.Outline(this, r, Vx.A(Text, 0.9f), Vx.L(1.5f));
                Put(r.Position.X, cy, Localization.Tr("Off"), Vx.Face.Semi, 20f, on ? Dim : Vx.OnBlue, half, 0);
                Put(r.Position.X + half, cy, Localization.Tr("On"), Vx.Face.Semi, 20f, on ? Vx.OnBlue : Dim, w - half, 0);
                break;
            case VxSetting.Kind.Do:
                Vx.Chevron(this, new Vector2(end - Vx.F(8), cy), 9f, 1, Text);
                if (It.Get is not null) Put(x, cy, It.Value, Vx.Face.Semi, 21f, null, end - x - Vx.F(30), 1);
                break;
            case VxSetting.Kind.Key:
                if (_waiting) { Put(x, cy, Localization.Tr("Press a key or button"), Vx.Face.Semi, 20f, Selected ? new Color("0b62b8") : Vx.Blue, end - x, 1); break; }
                string func = It.Bind!.Func;
                List<string> keys = func.StartsWith('*') ? new List<string> { func[1..] } : QcKeyBinder.KeysFor(QcKeyBinder.BoundFunc(func));
                if (keys.Count == 0) Put(x, cy, Localization.Tr("Not set"), Vx.Face.Semi, 20f, Dim, end - x, 1);
                float kx = end;
                for (int i = keys.Count - 1; i >= 0; i--)
                {
                    string k = KeyName(keys[i]);
                    float kw = Mathf.Max(Vx.F(27), Vx.Width(k, Vx.Face.Semi, 19f) + Vx.F(14));
                    kx -= kw;
                    VxPaint.KeyCap(this, kx, cy, k, 19f, Selected);
                    kx -= Vx.F(8);
                }
                break;
        }
    }

    /// <summary>"MWHEELUP" is the game's name for a key; this is a person's.</summary>
    internal static string KeyName(string key) => key.ToUpperInvariant() switch
    {
        var pad when VortexArena.Common.Input.GamepadKeys.Label(pad, VortexArena.Engine.Console.BindHints.Style) is { } label => Localization.Tr(label),
        "MOUSE1" => Localization.Tr("Left mouse"), "MOUSE2" => Localization.Tr("Right mouse"), "MOUSE3" => Localization.Tr("Middle mouse"),
        "MWHEELUP" => Localization.Tr("Wheel up"), "MWHEELDOWN" => Localization.Tr("Wheel down"),
        "UPARROW" or "UP" => Localization.Tr("Up"), "DOWNARROW" or "DOWN" => Localization.Tr("Down"), "LEFTARROW" or "LEFT" => Localization.Tr("Left"), "RIGHTARROW" or "RIGHT" => Localization.Tr("Right"),
        "SPACE" => Localization.Tr("Space"), "CTRL" => "Ctrl", "SHIFT" => "Shift", "ALT" => "Alt", "TAB" => "Tab", "ENTER" => "Enter", "ESCAPE" => "Esc", "BACKSPACE" => "Backspace",
        "PGUP" => "Page Up", "PGDN" => "Page Down", "INS" => "Insert", "DEL" => "Delete", "HOME" => "Home", "END" => "End", "SEMICOLON" => ";", "TILDE" => "~", "BACKQUOTE" => "`", "QUOTE" => "\"", "APOSTROPHE" => "'", "BACKSLASH" => "\\",
        { Length: > 5 } m when m.StartsWith("MOUSE", StringComparison.Ordinal) => $"{Localization.Tr("Mouse")} {m[5..]}",
        { Length: > 3 } m when m.StartsWith("KP_", StringComparison.Ordinal) => $"{Localization.Tr("Keypad")} {m[3..].ToLowerInvariant()}",
        { Length: 1 } m => m,
        var m => m.Replace('_', ' '),
    };

    private static bool TryParseSwatchColor(string value, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        if (trimmed.StartsWith('#'))
        {
            if (!Color.HtmlIsValid(trimmed)) return false;
            color = new Color(trimmed);
            return true;
        }
        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3
            && float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float r)
            && float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float g)
            && float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float b))
        {
            color = new Color(r, g, b).Clamp();
            return true;
        }
        return false;
    }
}

/// <summary>A narrow slider for a side column: name and value on one line, the blocks below.</summary>
public partial class VxBlocks : VxItem
{
    private readonly string _label;
    private readonly float _min, _max, _step;
    private readonly Func<float, string> _format;
    private readonly Action<float> _changed;
    private float _value;
    private bool _drag;

    public VxBlocks(string label, float value, float min, float max, float step, Func<float, string> format, Action<float> changed)
    {
        (_label, _value, _min, _max, _step, _format, _changed) = (Localization.Tr(label), value, min, max, step, format, changed);
        CustomMinimumSize = new Vector2(0f, Vx.F(58));
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
    }

    /// <summary>Twenty blocks, filled up to <paramref name="t"/> (0 to 1).</summary>
    public static void Paint(CanvasItem on, float x, float cy, float w, float gap, float t, Color ink)
    {
        float h = Vx.F(18), y = Mathf.Round(cy - h * 0.5f);
        int full = Mathf.RoundToInt(Mathf.Clamp(t, 0f, 1f) * 20f);
        for (int i = 0; i < 20; i++)
        {
            float a = Mathf.Round(x + i * (w + gap)), b = Mathf.Round(x + i * (w + gap) + w);
            on.DrawRect(new Rect2(a, y, b - a, h), Vx.A(ink, ink.A * (i < full ? 1f : 0.22f)));
        }
    }

    protected override void Paint()
    {
        Put(0f, Vx.F(14), _label, Vx.Face.Semi, 19f, Hot ? Vx.Frost : Vx.ChipText);
        Put(0f, Vx.F(14), _format(_value), Vx.Face.Semi, 19f, Vx.Frost, Size.X, 1);
        float gap = Vx.F(3);
        Paint(this, 0f, Vx.F(42), (Size.X - 19f * gap) / 20f, gap, (_value - _min) / (_max - _min), Vx.Frost);
    }

    public override void _GuiInput(InputEvent e)
    {
        if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left } b)
        {
            AcceptEvent();
            _drag = b.Pressed;
            if (b.Pressed) To(b.Position.X / Size.X * (_max - _min) + _min);
        }
        else if (e is InputEventMouseMotion m && _drag) To(m.Position.X / Size.X * (_max - _min) + _min);
        else if (VxKey.Is(e, VxKey.Left, true)) { AcceptEvent(); To(_value - _step); }
        else if (VxKey.Is(e, VxKey.Right, true)) { AcceptEvent(); To(_value + _step); }
    }

    private void To(float v)
    {
        v = Mathf.Clamp(Mathf.Round((v - _min) / _step) * _step + _min, _min, _max);
        if (Mathf.IsEqualApprox(v, _value)) return;
        _value = v;
        QueueRedraw();
        _changed(v);
    }
}
