using System;
using VortexArena.Common.Input;

namespace VortexArena.Engine.Console;

/// <summary>Which key hints the player wants to see (the cvar <c>cl_input_hints</c>).</summary>
public enum HintMode { Auto, Keyboard, Gamepad, None }

/// <summary>
/// What to call the key for a command in a text such as "press %s to respawn": the key bound to it on the device the
/// player is using, by the name a person knows it by. The one place that decides it, for the menu, the HUD and
/// messages alike. The game keeps <see cref="Device"/>, <see cref="Mode"/> and <see cref="Style"/> current.
/// </summary>
public static class BindHints
{
    public const string ModeCvar = "cl_input_hints";

    private static InputDevice _device;
    private static HintMode _mode;
    private static PadStyle _style;

    public static InputDevice Device { get => _device; set { if (_device != value) { _device = value; Version++; } } }
    public static HintMode Mode { get => _mode; set { if (_mode != value) { _mode = value; Version++; } } }
    public static PadStyle Style { get => _style; set { if (_style != value) { _style = value; Version++; } } }

    /// <summary>Goes up whenever hints already on screen may have become wrong.</summary>
    public static int Version { get; private set; }

    public static bool Shown => _mode != HintMode.None;

    /// <summary>The device hints are for: the player's choice, or else what was used last.</summary>
    public static InputDevice For => _mode switch { HintMode.Keyboard => InputDevice.Keyboard, HintMode.Gamepad => InputDevice.Gamepad, _ => _device };

    /// <summary>Names a key for the player. The game puts its own here, which knows the language.</summary>
    public static Func<string, string> Label { get; set; } = key => GamepadKeys.Label(key, _style) ?? key;

    public static HintMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "keyboard" or "1" => HintMode.Keyboard,
        "gamepad" or "2" => HintMode.Gamepad,
        "none" or "3" => HintMode.None,
        _ => HintMode.Auto,
    };

    /// <summary>
    /// The bind-table key for a command on the device hints are for, or null. When hints follow the device and this
    /// one has no key for the command, the other device's is better than none: it does work.
    /// </summary>
    public static string? KeyFor(string command)
    {
        if (!Shown) return null;
        bool pad = For == InputDevice.Gamepad;
        return Find(command, pad) ?? (_mode == HintMode.Auto ? Find(command, !pad) : null);
    }

    /// <summary>QC <c>getcommandkey(descriptivename, command)</c> for the player's device: the key's label, or
    /// <paramref name="fallback"/> ("jump") when there is none or the player wants no key hints.</summary>
    public static string CommandKey(string fallback, string command) => KeyFor(command) is { } key ? Label(key) : fallback;

    private static string? Find(string command, bool pad)
    {
        foreach (var (key, bound) in BindTable.List())
            if (GamepadKeys.IsPad(key) == pad && BindTable.SameCommand(bound, command)) return key;
        return null;
    }
}
