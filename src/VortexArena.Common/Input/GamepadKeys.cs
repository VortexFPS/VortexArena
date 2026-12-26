using System;
using System.Collections.Generic;

namespace VortexArena.Common.Input;

/// <summary>Whose names a gamepad has printed on its buttons.</summary>
public enum PadStyle { Xbox, PlayStation, Nintendo }

/// <summary>
/// The gamepad's buttons as bindable keys. The names are DarkPlaces' (keys.c keynames[]: X360_A, X360_LEFT_TRIGGER),
/// which name a place on the pad, not a letter: X360_A is the lower face button of any pad. A bind therefore works on
/// every pad, and only the label follows the maker.
/// </summary>
public static class GamepadKeys
{
    public const string LeftTrigger = "X360_LEFT_TRIGGER", RightTrigger = "X360_RIGHT_TRIGGER", Start = "X360_START",
        A = "X360_A", B = "X360_B", LeftShoulder = "X360_LEFT_SHOULDER", RightShoulder = "X360_RIGHT_SHOULDER";

    // Button: SDL's number for it, which is also Godot's JoyButton; -1 for the triggers, which are axes.
    // DarkPlaces has no names for the back paddles; they take JOY13..JOY16, which Xonotic leaves free.
    private static readonly (string Key, int Button, string Xbox, string PlayStation, string Nintendo)[] All =
    {
        (A, 0, "A", "Cross", "B"), (B, 1, "B", "Circle", "A"), ("X360_X", 2, "X", "Square", "Y"), ("X360_Y", 3, "Y", "Triangle", "X"),
        ("X360_BACK", 4, "View", "Share", "-"), (Start, 6, "Menu", "Options", "+"),
        ("X360_LEFT_THUMB", 7, "LS", "L3", "LS"), ("X360_RIGHT_THUMB", 8, "RS", "R3", "RS"),
        (LeftShoulder, 9, "LB", "L1", "L"), (RightShoulder, 10, "RB", "R1", "R"),
        ("X360_DPAD_UP", 11, "D-pad up", "D-pad up", "D-pad up"), ("X360_DPAD_DOWN", 12, "D-pad down", "D-pad down", "D-pad down"),
        ("X360_DPAD_LEFT", 13, "D-pad left", "D-pad left", "D-pad left"), ("X360_DPAD_RIGHT", 14, "D-pad right", "D-pad right", "D-pad right"),
        ("JOY13", 16, "P1", "P1", "P1"), ("JOY14", 17, "P2", "P2", "P2"), ("JOY15", 18, "P3", "P3", "P3"), ("JOY16", 19, "P4", "P4", "P4"),
        (LeftTrigger, -1, "LT", "L2", "ZL"), (RightTrigger, -1, "RT", "R2", "ZR"),
    };

    public static IEnumerable<string> Names { get { foreach (var k in All) yield return k.Key; } }

    /// <summary>The key a button (SDL's number) is bound by, or null for one that cannot be bound.</summary>
    public static string? FromButton(int button)
    {
        if (button >= 0)
            foreach (var k in All) if (k.Button == button) return k.Key;
        return null;
    }

    /// <summary>The name as the bind table spells it, or null when it is not a button of a gamepad.</summary>
    public static string? Canonical(string? name)
    {
        foreach (var k in All) if (string.Equals(k.Key, name, StringComparison.OrdinalIgnoreCase)) return k.Key;
        return null;
    }

    public static bool IsPad(string? key) => Canonical(key) is not null;

    /// <summary>What is printed on the button, in English; null when it is not a button of a gamepad.</summary>
    public static string? Label(string? key, PadStyle style)
    {
        foreach (var k in All)
            if (string.Equals(k.Key, key, StringComparison.OrdinalIgnoreCase))
                return style switch { PadStyle.PlayStation => k.PlayStation, PadStyle.Nintendo => k.Nintendo, _ => k.Xbox };
        return null;
    }

    /// <summary>The maker, from the name the system gives the pad.</summary>
    public static PadStyle StyleOf(string? padName)
    {
        bool Has(string s) => padName?.Contains(s, StringComparison.OrdinalIgnoreCase) == true;
        if (Has("PS3") || Has("PS4") || Has("PS5") || Has("DualSense") || Has("DualShock") || Has("PlayStation") || Has("Sony")) return PadStyle.PlayStation;
        if (Has("Nintendo") || Has("Switch") || Has("Joy-Con")) return PadStyle.Nintendo;
        return PadStyle.Xbox;
    }
}
