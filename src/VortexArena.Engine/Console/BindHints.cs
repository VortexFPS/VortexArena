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

    private static readonly object s_stateGate = new();
    private static InputDevice _device;
    private static HintMode _mode;
    private static PadStyle _style;
    private static int _version;

    public static InputDevice Device
    {
        get { lock (s_stateGate) return _device; }
        set { lock (s_stateGate) { if (_device != value) { _device = value; _version++; } } }
    }

    public static HintMode Mode
    {
        get { lock (s_stateGate) return _mode; }
        set { lock (s_stateGate) { if (_mode != value) { _mode = value; _version++; } } }
    }

    public static PadStyle Style
    {
        get { lock (s_stateGate) return _style; }
        set { lock (s_stateGate) { if (_style != value) { _style = value; _version++; } } }
    }

    /// <summary>Goes up whenever hints already on screen may have become wrong.</summary>
    public static int Version { get { lock (s_stateGate) return _version; } }

    public static bool Shown { get { lock (s_stateGate) return _mode != HintMode.None; } }

    /// <summary>The device hints are for: the player's choice, or else what was used last.</summary>
    public static InputDevice For
    {
        get
        {
            lock (s_stateGate)
                return _mode switch { HintMode.Keyboard => InputDevice.Keyboard, HintMode.Gamepad => InputDevice.Gamepad, _ => _device };
        }
    }

    /// <summary>Names a key for the player. The game puts its own here, which knows the language.</summary>
    public static Func<string, string> Label { get; set; } = key => GamepadKeys.Label(key, Style) ?? key;

    public static HintMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "keyboard" or "1" => HintMode.Keyboard,
        "gamepad" or "2" => HintMode.Gamepad,
        "none" or "3" => HintMode.None,
        _ => HintMode.Auto,
    };

    private static int s_cachedBindVersion = int.MinValue;
    private static int s_cachedHintVersion = int.MinValue;
    private static readonly System.Collections.Generic.Dictionary<string, string?> s_keyForCache = new(StringComparer.Ordinal);

    /// <summary>
    /// The bind-table key for a command on the device hints are for, or null. When hints follow the device and this
    /// one has no key for the command, the other device's is better than none: it does work.
    /// </summary>
    public static string? KeyFor(string command)
    {
        int hv;
        HintMode mode;
        InputDevice target;
        int bv = BindTable.Version;
        lock (s_stateGate)
        {
            mode = _mode;
            if (mode == HintMode.None) return null;
            hv = _version;
            target = mode switch { HintMode.Keyboard => InputDevice.Keyboard, HintMode.Gamepad => InputDevice.Gamepad, _ => _device };
            if (s_cachedBindVersion == bv && s_cachedHintVersion == hv
                && s_keyForCache.TryGetValue(command, out string? cached))
            {
                return cached;
            }
        }

        // Capture a synchronized immutable snapshot of BindTable together with its exact version so concurrent
        // Bind/Unbind/UnbindAll/Reset calls can never pair old entries with a newer version.
        (int snapVer, var entries) = BindTable.SnapshotOrdered();
        bool pad = target == InputDevice.Gamepad;
        string? resolved = Find(entries, command, pad) ?? (mode == HintMode.Auto ? Find(entries, command, !pad) : null);

        lock (s_stateGate)
        {
            if (_version == hv)
            {
                if (s_cachedBindVersion != snapVer || s_cachedHintVersion != hv)
                {
                    s_keyForCache.Clear();
                    s_cachedBindVersion = snapVer;
                    s_cachedHintVersion = hv;
                }
                s_keyForCache[command] = resolved;
            }
        }
        return resolved;
    }

    /// <summary>QC <c>getcommandkey(descriptivename, command)</c> for the player's device: the key's label, or
    /// <paramref name="fallback"/> ("jump") when there is none or the player wants no key hints.</summary>
    /// <remarks>Caches only <see cref="KeyFor"/>; <see cref="Label"/> is resolved live so custom label providers
    /// and runtime language changes take effect immediately.</remarks>
    public static string CommandKey(string fallback, string command)
        => !Shown ? fallback : KeyFor(command) is { } key ? Label(key) : fallback;

    private static string? Find(System.Collections.Generic.KeyValuePair<string, string>[] entries, string command, bool pad)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            var kv = entries[i];
            if (GamepadKeys.IsPad(kv.Key) == pad && BindTable.SameCommand(kv.Value, command))
                return kv.Key;
        }
        return null;
    }
}
