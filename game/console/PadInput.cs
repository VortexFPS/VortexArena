using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Input;
using VortexArena.Engine.Console;
using VortexArena.Game.Menu;
using VortexArena.Game.Menu.Vortex;

namespace VortexArena.Game.Console;

/// <summary>
/// The gamepad, for the whole session. It turns triggers into buttons, puts the movement stick into the bind table,
/// answers how far the look stick turned the view, and keeps <see cref="BindHints"/> told which device was used last.
///
/// <para>The menu reads the pad by itself. The small windows of a match (the quick menu, the map vote, the scoreboard,
/// chat) only know keys, so while one is open the pad types arrows, Enter and Escape for them.</para>
///
/// <para>It has to see every event before anyone else does: the shell adds it as its last child, and Godot asks the
/// last node first.</para>
/// </summary>
public sealed partial class PadInput : Node
{
    /// <summary>The device number on keys the pad types. They must not count as the player using the keyboard.
    /// Not -2: Godot keeps that for itself and shows such events to no script.</summary>
    public const int TypedDevice = 1000;

    /// <summary>True while something in the match is open that only understands keys. The match sets it.</summary>
    public static Func<bool>? WantsKeys;

    private static PadInput? _instance;

    private readonly InputDeviceTracker _tracker = new();
    private readonly Dictionary<(int Device, JoyAxis Axis), TriggerButton> _triggers = new();
    private readonly HashSet<string> _swallow = new();      // pressed for something else, so the release is not a bind's
    private GamepadSettings _settings;
    private bool _settingsStale = true, _away;
    private int _pad;                                       // the device number of the pad used last
    private Vector2I _typedArrow;
    private JoyAxis _captured = JoyAxis.Invalid;            // the trigger that was just bound, until it is let go
    private ulong _edgeOf;                                  // the event that moved a trigger across its edge
    private bool _edgeDown;

    public override void _Ready()
    {
        _instance = this;
        ProcessMode = ProcessModeEnum.Always;
        ProcessPriority = -1000;        // before the match samples its input
        BindHints.Label = Label;
        // Godot's own "accept" has the keyboard's Enter and Space and no gamepad button, so A pressed nothing in a menu.
        var accept = new InputEventJoypadButton { ButtonIndex = JoyButton.A, Device = -1 };
        if (!InputMap.ActionHasEvent("ui_accept", accept)) InputMap.ActionAddEvent("ui_accept", accept);
        MenuState.Cvars.Changed += CvarChanged;
        Input.Singleton.JoyConnectionChanged += Connection;
    }

    public override void _ExitTree()
    {
        MenuState.Cvars.Changed -= CvarChanged;
        Input.Singleton.JoyConnectionChanged -= Connection;
        BindTable.SetStick(0f, 0f);
        if (_instance == this) _instance = null;
    }

    private void CvarChanged(string name)
    {
        if (name.StartsWith("cl_gamepad_", StringComparison.OrdinalIgnoreCase) || name.Equals(GamepadSettings.EnableCvar, StringComparison.OrdinalIgnoreCase)
            || name.Equals(BindHints.ModeCvar, StringComparison.OrdinalIgnoreCase)) _settingsStale = true;
    }

    private void ReadSettings()
    {
        if (!_settingsStale) return;
        _settingsStale = false;
        bool was = _settings.Enabled;
        _settings = GamepadSettings.Read(MenuState.Cvars);
        BindHints.Mode = BindHints.ParseMode(MenuState.Cvars.GetString(BindHints.ModeCvar));
        if (was && !_settings.Enabled)
        {
            ReleaseButtons();
            _tracker.Button(InputDevice.Keyboard);
            BindHints.Device = _tracker.Last;
        }
    }

    // ------------------------------------------------------------------------------------------------ for others

    /// <summary>The bind-table key of a gamepad button or trigger that this event presses or lets go, or null for any
    /// other event, a trigger that only moved included.</summary>
    public static string? KeyOf(InputEvent e, out bool pressed)
    {
        pressed = false;
        switch (e)
        {
            case InputEventJoypadButton b:
                pressed = b.Pressed;
                return GamepadKeys.FromButton((int)b.ButtonIndex);
            case InputEventJoypadMotion { Axis: JoyAxis.TriggerLeft or JoyAxis.TriggerRight } m when _instance is { } pad && pad._edgeOf == m.GetInstanceId():
                pressed = pad._edgeDown;
                return m.Axis == JoyAxis.TriggerLeft ? GamepadKeys.LeftTrigger : GamepadKeys.RightTrigger;
            default:
                return null;
        }
    }

    /// <summary>The degrees the look stick adds to yaw (left positive) and pitch (down positive) in a frame this long.</summary>
    public static (float Yaw, float Pitch) Look(float seconds)
    {
        if (_instance is not { } pad || !pad.Live) return (0f, 0f);
        Vector2 s = pad.Stick(!pad._settings.SwapSticks);
        return GamepadMath.Look(s.X, s.Y, pad._settings, seconds);
    }

    /// <summary>Raw look-stick deflection in [-1, 1] (zeroed inside the look deadzone) for radial wheel selection.</summary>
    public static Vector2 RawLookStick()
    {
        if (_instance is not { } pad || !pad.Live) return Vector2.Zero;
        Vector2 s = pad.Stick(!pad._settings.SwapSticks);
        float dz = Mathf.Max(0.18f, pad._settings.LookDeadZone);
        return s.Length() < dz ? Vector2.Zero : s;
    }

    /// <summary>The player was hurt: shake the pad, if that is what they play with.</summary>
    public static void Hurt(float damage)
    {
        if (_instance is not { } pad || !pad.Live || pad._settings.Vibration <= 0f || pad._tracker.Last != InputDevice.Gamepad) return;
        float hard = Mathf.Clamp(damage / 60f, 0.15f, 1f) * pad._settings.Vibration;
        Input.StartJoyVibration(pad._pad, hard, hard * 0.6f, 0.12f + 0.2f * hard);
    }

    /// <summary>A key's name for a person: what the pad has printed on it, or the keyboard name the settings show.</summary>
    public static string Label(string key) =>
        GamepadKeys.Label(key, BindHints.Style) is { } pad ? Localization.Tr(pad) : VxSettingRow.KeyName(BindInput.EngineKeyName(key));

    // -------------------------------------------------------------------------------------------------- the pad

    private bool Live => _settings.Enabled && !_away;

    private Vector2 Stick(bool right) => right
        ? new Vector2(Input.GetJoyAxis(_pad, JoyAxis.RightX), Input.GetJoyAxis(_pad, JoyAxis.RightY))
        : new Vector2(Input.GetJoyAxis(_pad, JoyAxis.LeftX), Input.GetJoyAxis(_pad, JoyAxis.LeftY));

    public override void _Process(double delta)
    {
        using var _ = Prof.Sample("gamepad");
        ReadSettings();
        float forward = 0f, side = 0f;
        if (Live && !MouseCapture.MenuWantsCursor && !ConsoleState.IsOpen && !Hud.ChatPrompt.IsOpen
            && !Client.ScreenshotCommentPrompt.IsOpen && !GetTree().Paused)
        {
            Vector2 s = Stick(_settings.SwapSticks);
            (forward, side) = GamepadMath.Move(s.X, s.Y, _settings);
        }
        BindTable.SetStick(forward, side);
    }

    public override void _Input(InputEvent e)
    {
        ReadSettings();
        bool pad = e is InputEventJoypadButton or InputEventJoypadMotion;
        if (pad && !Live)
        {
            GetViewport().SetInputAsHandled();
            return;
        }
        if (Track(e))
        {
            BindHints.Device = _tracker.Last;
            if (_tracker.Last == InputDevice.Gamepad) BindHints.Style = GamepadKeys.StyleOf(Input.GetJoyName(_pad));
        }
        if (!pad) return;
        string? key = KeyOf(e, out bool down);
        if (QcKeyBinder.AnyGrabbing)
        {
            // A settings row is waiting for the button to bind. The rest of a trigger's way is not a key press as well.
            if (down && e is InputEventJoypadMotion bound) _captured = bound.Axis;
            return;
        }
        if (e is InputEventJoypadMotion rest && rest.Axis == _captured)
        {
            if (rest.AxisValue < 0.3f) _captured = JoyAxis.Invalid;
            GetViewport().SetInputAsHandled();
            return;
        }

        if (key is not null)
        {
            if (!down) { if (_swallow.Remove(key)) GetViewport().SetInputAsHandled(); }
            else if (KeyToType(key) is { } typed)
            {
                _swallow.Add(key);
                GetViewport().SetInputAsHandled();
                Type(typed);
            }
        }
        else if (e is InputEventJoypadMotion { Axis: JoyAxis.LeftX or JoyAxis.LeftY } stick && TypesKeys) TypeArrow(stick);
    }

    /// <summary>Notes what the event says about the device in use. True when that changed, or another pad took over.</summary>
    private bool Track(InputEvent e)
    {
        switch (e)
        {
            case InputEventKey { Pressed: true, Echo: false } k when k.Device != TypedDevice:
            case InputEventMouseButton { Pressed: true }:
                return _tracker.Button(InputDevice.Keyboard);
            case InputEventMouseMotion m:
                return _tracker.Mouse(m.Relative.Length(), Time.GetTicksMsec() * 0.001); // capture-audit: prompt glyph mouse/pad switcher; input cut off under capture
            case InputEventJoypadButton { Pressed: true } b:
                return _tracker.Button(InputDevice.Gamepad) | Use(b.Device);
            case InputEventJoypadMotion m:
                if (m.Axis is JoyAxis.TriggerLeft or JoyAxis.TriggerRight)
                {
                    TriggerButton t = _triggers.GetValueOrDefault((m.Device, m.Axis));
                    if (t.Move(m.AxisValue) is { } down) (_edgeOf, _edgeDown) = (m.GetInstanceId(), down);
                    _triggers[(m.Device, m.Axis)] = t;
                }
                return _tracker.Axis(m.AxisValue) | (Mathf.Abs(m.AxisValue) >= 0.5f && Use(m.Device));
            default:
                return false;
        }
    }

    private bool Use(int device)
    {
        if (_pad == device) return false;
        _pad = device;
        return true;
    }

    // ------------------------------------------------------------------------------- keys for what knows only keys

    private static bool TypesKeys => !MouseCapture.MenuWantsCursor && (ConsoleState.IsOpen || WantsKeys?.Invoke() == true);

    private static Key? KeyToType(string key)
    {
        // Escape is what knows how to get out of everything a match can have open, and opens the menu when nothing is.
        if (MenuCommand.InMatch?.Invoke() == true && string.Equals(BindTable.Get(key), "togglemenu", StringComparison.OrdinalIgnoreCase)) return Key.Escape;
        if (!TypesKeys) return null;
        return key switch
        {
            GamepadKeys.A => Key.Enter, GamepadKeys.B => Key.Escape,
            "X360_DPAD_UP" => Key.Up, "X360_DPAD_DOWN" => Key.Down, "X360_DPAD_LEFT" => Key.Left, "X360_DPAD_RIGHT" => Key.Right,
            _ => null,
        };
    }

    private void TypeArrow(InputEventJoypadMotion m)
    {
        bool x = m.Axis == JoyAxis.LeftX;
        int was = x ? _typedArrow.X : _typedArrow.Y;
        int now = Mathf.Abs(m.AxisValue) > 0.6f ? Math.Sign(m.AxisValue) : Mathf.Abs(m.AxisValue) < 0.4f ? 0 : was;
        if (now == was) return;
        if (x) _typedArrow.X = now; else _typedArrow.Y = now;
        if (now != 0) Type(x ? now > 0 ? Key.Right : Key.Left : now > 0 ? Key.Down : Key.Up);
    }

    private static void Type(Key key)
    {
        foreach (bool down in new[] { true, false })
            Input.ParseInputEvent(new InputEventKey { Keycode = key, PhysicalKeycode = key, Pressed = down, Device = TypedDevice });
    }

    // ------------------------------------------------------------------------------------------- losing the pad

    public override void _Notification(int what)
    {
        if (what == NotificationApplicationFocusOut) { _away = true; ReleaseButtons(); }
        else if (what == NotificationApplicationFocusIn) _away = false;
    }

    private void Connection(long device, bool connected)
    {
        if (connected || device != _pad) return;
        ReleaseButtons();
        if (_tracker.Button(InputDevice.Keyboard)) BindHints.Device = _tracker.Last;
        var left = Input.GetConnectedJoypads();
        if (left.Count > 0) _pad = left[0];
    }

    /// <summary>No release will come for what is held now, so give it here.</summary>
    private void ReleaseButtons()
    {
        foreach (string key in GamepadKeys.Names) BindTable.HandleBind(key, false, MenuCommand.Run);
        BindTable.SetStick(0f, 0f);
        _triggers.Clear();
        _swallow.Clear();
        _typedArrow = Vector2I.Zero;
    }
}
