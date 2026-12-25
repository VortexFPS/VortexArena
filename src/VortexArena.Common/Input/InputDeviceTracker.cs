using System;

namespace VortexArena.Common.Input;

public enum InputDevice { Keyboard, Gamepad }

/// <summary>
/// Which device the player used last. Buttons say so at once. A stick has to be pushed half way and a mouse has to
/// travel, so a drifting stick or a knocked desk does not switch the hints back and forth.
/// </summary>
public sealed class InputDeviceTracker
{
    private const float StickAt = 0.5f, MouseTravel = 40f;
    private const double MousePause = 0.4;     // seconds without movement after which the travel starts over

    private float _travel;
    private double _movedAt = double.NegativeInfinity;

    public InputDevice Last { get; private set; } = InputDevice.Keyboard;

    /// <summary>A key or a button went down. Returns true when that switched the device.</summary>
    public bool Button(InputDevice device)
    {
        _travel = 0f;
        if (Last == device) return false;
        Last = device;
        return true;
    }

    /// <summary>A stick or a trigger moved, to this distance from rest.</summary>
    public bool Axis(float value) => MathF.Abs(value) >= StickAt && Button(InputDevice.Gamepad);

    /// <summary>The mouse moved by so many pixels, at a time in seconds.</summary>
    public bool Mouse(float pixels, double now)
    {
        if (Last == InputDevice.Keyboard) return false;
        if (now - _movedAt > MousePause) _travel = 0f;
        _movedAt = now;
        _travel += MathF.Abs(pixels);
        return _travel >= MouseTravel && Button(InputDevice.Keyboard);
    }
}
