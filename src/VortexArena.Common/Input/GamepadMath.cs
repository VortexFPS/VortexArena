using System;
using VortexArena.Common.Services;

namespace VortexArena.Common.Input;

/// <summary>What the player set for the gamepad, read from the cvars once per change.</summary>
public readonly record struct GamepadSettings(bool Enabled, float LookSpeedH, float LookSpeedV, float MoveDeadZone, float LookDeadZone,
    float Curve, bool Invert, bool SwapSticks, float Vibration)
{
    public const string EnableCvar = "joy_enable", LookHCvar = "cl_gamepad_look_h", LookVCvar = "cl_gamepad_look_v", MoveZoneCvar = "cl_gamepad_deadzone_move",
        LookZoneCvar = "cl_gamepad_deadzone_look", CurveCvar = "cl_gamepad_curve", InvertCvar = "cl_gamepad_invert", SwapCvar = "cl_gamepad_swapsticks",
        VibrationCvar = "cl_gamepad_vibration";

    public static GamepadSettings Read(ICvarService c)
    {
        float Get(string name, float low, float high)
        {
            float v = c.GetFloat(name);
            return float.IsFinite(v) ? System.Math.Clamp(v, low, high) : low;
        }
        return new(c.GetFloat(EnableCvar) != 0f, Get(LookHCvar, 0f, 1080f), Get(LookVCvar, 0f, 1080f), Get(MoveZoneCvar, 0f, 0.9f), Get(LookZoneCvar, 0f, 0.9f),
            Get(CurveCvar, 1f, 4f), c.GetFloat(InvertCvar) != 0f, c.GetFloat(SwapCvar) != 0f, Get(VibrationCvar, 0f, 1f));
    }
}

/// <summary>From a stick's raw position to movement and view angles. X is right, Y is down (towards the player), as SDL has them.</summary>
public static class GamepadMath
{
    /// <summary>A worn stick may stop just short of its edge; this much counts as fully pushed.</summary>
    private const float FullAt = 0.98f;

    /// <summary>
    /// A round dead zone, measured on the stick's distance from the middle, so directions stay true. What is left of
    /// the way out is stretched to 0..1 (no jump at the edge of the zone) and bent by <paramref name="curve"/>:
    /// 1 is a straight line, higher is finer near the middle.
    /// </summary>
    public static (float X, float Y) Stick(float x, float y, float deadZone, float curve = 1f)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return (0f, 0f);
        float length = MathF.Sqrt(x * x + y * y);
        if (length <= deadZone || length <= 0f) return (0f, 0f);
        float t = System.Math.Clamp((length - deadZone) / MathF.Max(FullAt - deadZone, 0.01f), 0f, 1f);
        float scale = MathF.Pow(t, curve) / length;
        return (x * scale, y * scale);
    }

    /// <summary>Movement as the keys give it: forward and right positive, each -1..1.</summary>
    public static (float Forward, float Side) Move(float x, float y, in GamepadSettings s)
    {
        (x, y) = Stick(x, y, s.MoveDeadZone);
        return (-y, x);
    }

    /// <summary>
    /// The turn for one frame, in degrees to add to the view's yaw (left positive) and pitch (down positive).
    /// A held stick turns at a speed, so the frame's length is all that decides how far.
    /// </summary>
    public static (float Yaw, float Pitch) Look(float x, float y, in GamepadSettings s, float seconds)
    {
        if (!(seconds > 0f)) return (0f, 0f);
        (x, y) = Stick(x, y, s.LookDeadZone, s.Curve);
        return (-x * s.LookSpeedH * seconds, (s.Invert ? -y : y) * s.LookSpeedV * seconds);
    }
}

/// <summary>A trigger as a button. It lets go lower than it presses, so a finger resting on the edge does not chatter.</summary>
public struct TriggerButton
{
    private const float PressAt = 0.5f, ReleaseAt = 0.4f;     // DarkPlaces' joy_sdl2_trigger_deadzone is 0.5

    public bool Down { get; private set; }

    /// <summary>The new state when this position changed it, otherwise null.</summary>
    public bool? Move(float value)
    {
        bool down = Down ? value > ReleaseAt : value >= PressAt;
        if (down == Down) return null;
        Down = down;
        return down;
    }
}
