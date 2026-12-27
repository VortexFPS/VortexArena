using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Input;

namespace VortexArena.Engine.Console;

/// <summary>
/// Pure Godot-free translation between DarkPlaces/Xonotic engine key tokens (from <c>binds-xonotic.cfg</c>,
/// <c>vortex-binds.cfg</c>, <c>config.cfg</c>, and the console <c>bind</c>/<c>unbind</c> commands) and the
/// canonical key strings that live Godot <c>InputEvent</c>s encode to (via <c>OS.GetKeycodeString</c> for
/// keyboard keys, engine names for mouse buttons, and DarkPlaces names for gamepad buttons).
/// </summary>
public static class BindKeyNames
{
    private static readonly string[] MouseNames =
    {
        "MOUSE1", "MOUSE2", "MOUSE3", "MOUSE4", "MOUSE5", "MWHEELUP", "MWHEELDOWN",
    };

    /// <summary>
    /// Every printable ASCII punctuation character mapped to the canonical Godot 4 <c>OS.GetKeycodeString</c>
    /// name (<c>core/os/keyboard.cpp</c>) and its DarkPlaces <c>keys.c</c> display/engine name.
    /// </summary>
    public static readonly (char Symbol, string GodotName, string EngineName)[] PunctuationKeys =
    {
        ('!', "Exclam", "!"),
        ('"', "QuoteDbl", "QUOTE"),
        ('#', "NumberSign", "#"),
        ('$', "Dollar", "$"),
        ('%', "Percent", "%"),
        ('&', "Ampersand", "&"),
        ('\'', "Apostrophe", "APOSTROPHE"),
        ('(', "ParenLeft", "("),
        (')', "ParenRight", ")"),
        ('*', "Asterisk", "*"),
        ('+', "Plus", "+"),
        (',', "Comma", ","),
        ('-', "Minus", "-"),
        ('.', "Period", "."),
        ('/', "Slash", "/"),
        (':', "Colon", ":"),
        (';', "Semicolon", "SEMICOLON"),
        ('<', "Less", "<"),
        ('=', "Equal", "="),
        ('>', "Greater", ">"),
        ('?', "Question", "?"),
        ('@', "At", "@"),
        ('[', "BracketLeft", "["),
        ('\\', "BackSlash", "BACKSLASH"),
        (']', "BracketRight", "]"),
        ('^', "AsciiCircum", "^"),
        ('_', "Underscore", "_"),
        ('`', "QuoteLeft", "BACKQUOTE"),
        ('{', "BraceLeft", "{"),
        ('|', "Bar", "|"),
        ('}', "BraceRight", "}"),
        ('~', "AsciiTilde", "TILDE"),
    };

    /// <summary>
    /// DarkPlaces named keys (<c>keys.c</c> <c>keynames[]</c>) mapped to their canonical Godot 4
    /// <c>OS.GetKeycodeString</c> names. Order matters for reverse lookup: when two DarkPlaces aliases share a
    /// Godot key (e.g. <c>KP_INS</c> and <c>KP_0</c>), the first entry is the canonical engine name returned by
    /// <see cref="EngineKeyName"/>.
    /// </summary>
    private static readonly (string EngineName, string GodotName)[] NamedKeyPairs =
    {
        // modifiers / whitespace / control
        ("SHIFT", "Shift"),
        ("CTRL", "Ctrl"),
        ("ALT", "Alt"),
        ("SPACE", "Space"),
        ("ENTER", "Enter"),
        ("ESCAPE", "Escape"),
        ("BACKSPACE", "Backspace"),
        ("TAB", "Tab"),
        ("PAUSE", "Pause"),
        ("CAPSLOCK", "CapsLock"),
        ("NUMLOCK", "NumLock"),
        ("SCROLLOCK", "ScrollLock"),
        ("PRINTSCREEN", "Print"),
        // arrows
        ("UPARROW", "Up"),
        ("DOWNARROW", "Down"),
        ("LEFTARROW", "Left"),
        ("RIGHTARROW", "Right"),
        // navigation cluster
        ("INS", "Insert"),
        ("DEL", "Delete"),
        ("HOME", "Home"),
        ("END", "End"),
        ("PGUP", "PageUp"),
        ("PGDN", "PageDown"),
        // function keys
        ("F1", "F1"), ("F2", "F2"), ("F3", "F3"), ("F4", "F4"),
        ("F5", "F5"), ("F6", "F6"), ("F7", "F7"), ("F8", "F8"),
        ("F9", "F9"), ("F10", "F10"), ("F11", "F11"), ("F12", "F12"),
        // keypad (keys.c KP_*) — primary names first, numeric aliases second
        ("KP_INS", "Kp 0"), ("KP_0", "Kp 0"),
        ("KP_END", "Kp 1"), ("KP_1", "Kp 1"),
        ("KP_DOWNARROW", "Kp 2"), ("KP_2", "Kp 2"),
        ("KP_PGDN", "Kp 3"), ("KP_3", "Kp 3"),
        ("KP_LEFTARROW", "Kp 4"), ("KP_4", "Kp 4"),
        ("KP_5", "Kp 5"),
        ("KP_RIGHTARROW", "Kp 6"), ("KP_6", "Kp 6"),
        ("KP_HOME", "Kp 7"), ("KP_7", "Kp 7"),
        ("KP_UPARROW", "Kp 8"), ("KP_8", "Kp 8"),
        ("KP_PGUP", "Kp 9"), ("KP_9", "Kp 9"),
        ("KP_DEL", "Kp Period"), ("KP_PERIOD", "Kp Period"),
        ("KP_SLASH", "Kp Divide"), ("KP_DIVIDE", "Kp Divide"),
        ("KP_MULTIPLY", "Kp Multiply"),
        ("KP_MINUS", "Kp Subtract"),
        ("KP_PLUS", "Kp Add"),
        ("KP_ENTER", "Kp Enter"),
    };

    private static readonly Dictionary<char, string> PunctuationToGodot = BuildPunctuationToGodot();
    private static readonly Dictionary<string, string> EngineToGodot = BuildEngineToGodot();
    private static readonly Dictionary<string, string> GodotToEngine = BuildGodotToEngine();
    private static readonly Dictionary<string, string> CanonicalGodotNames = BuildCanonicalGodotNames();
    private static readonly HashSet<string> MouseNameSet = new(MouseNames, StringComparer.OrdinalIgnoreCase);

    private static Dictionary<char, string> BuildPunctuationToGodot()
    {
        var map = new Dictionary<char, string>(PunctuationKeys.Length);
        foreach (var (symbol, godot, _) in PunctuationKeys)
            map[symbol] = godot;
        return map;
    }

    private static Dictionary<string, string> BuildEngineToGodot()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (engine, godot) in NamedKeyPairs)
            map[engine] = godot;
        foreach (var (_, godot, engine) in PunctuationKeys)
            if (engine.Length > 1)
                map[engine] = godot;
        return map;
    }

    private static Dictionary<string, string> BuildGodotToEngine()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (engine, godot) in NamedKeyPairs)
            map.TryAdd(godot, engine);
        foreach (var (_, godot, engine) in PunctuationKeys)
            map.TryAdd(godot, engine);
        return map;
    }

    private static Dictionary<string, string> BuildCanonicalGodotNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, godot) in NamedKeyPairs)
            map.TryAdd(godot, godot);
        foreach (var (_, godot, _) in PunctuationKeys)
            map.TryAdd(godot, godot);
        return map;
    }

    /// <summary>
    /// Every key string the console can meaningfully complete for <c>bind</c>/<c>unbind</c>: mouse buttons,
    /// A–Z, 0–9, gamepad keys, named keys, and punctuation keys in their canonical bind-table spelling.
    /// </summary>
    public static IReadOnlyList<string> CompletionKeyNames => _completionKeyNames ??= BuildCompletionKeyNames();

    private static IReadOnlyList<string>? _completionKeyNames;

    private static IReadOnlyList<string> BuildCompletionKeyNames()
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string mouse in MouseNames)
            names.Add(mouse);
        for (char c = 'A'; c <= 'Z'; c++)
            names.Add(c.ToString());
        for (char c = '0'; c <= '9'; c++)
            names.Add(c.ToString());
        foreach (string pad in GamepadKeys.Names)
            names.Add(pad);
        foreach (string godot in CanonicalGodotNames.Values)
            names.Add(godot);
        return names.ToList();
    }

    /// <summary>
    /// Translate an engine or config key token (<c>w</c>, <c>,</c>, <c>SEMICOLON</c>, <c>BACKQUOTE</c>,
    /// <c>UPARROW</c>, <c>MOUSE1</c>, <c>X360_A</c>, or an already-canonical Godot name like <c>Comma</c> or
    /// <c>BracketLeft</c>) into the canonical <see cref="BindTable"/> key string that a live Godot key press
    /// produces. Returns null for empty, control, or unmappable tokens (e.g. <c>JOY1</c>..<c>JOY12</c>).
    /// </summary>
    public static string? TranslateEngineKey(string? engineName) => TranslateEngineKey(engineName, null);

    /// <summary>
    /// Translate an engine or config key token into the canonical <see cref="BindTable"/> key string, with an
    /// optional host fallback (wrapping <c>OS.FindKeycodeFromString</c> / <c>OS.GetKeycodeString</c>) for
    /// extended keys not in the built-in table.
    /// </summary>
    public static string? TranslateEngineKey(string? engineName, Func<string, string?>? resolveHostKey)
    {
        if (string.IsNullOrWhiteSpace(engineName))
            return null;
        string n = engineName.Trim();

        // Already-canonical mouse names (engine semantics) — pass through upper-cased.
        if (MouseNameSet.Contains(n))
            return n.ToUpperInvariant();

        // Single printable character: ASCII letters upper-case, ASCII digits stay digits, and printable ASCII
        // punctuation maps to the Godot OS.GetKeycodeString name that live key events produce.
        if (n.Length == 1)
        {
            char c = n[0];
            if (char.IsControl(c) || c == ' ')
                return null;
            if (char.IsLetter(c))
                return char.ToUpperInvariant(c).ToString();
            if (PunctuationToGodot.TryGetValue(c, out string? punct))
                return punct;
            return n;
        }

        if (GamepadKeys.Canonical(n) is { } pad)
            return pad;

        // DarkPlaces engine key names (keys.c, including written-out punctuation like SEMICOLON / BACKQUOTE).
        if (EngineToGodot.TryGetValue(n, out string? godotName))
            return godotName;

        // Already a canonical Godot key name (what WriteBindings persists and live events encode to).
        if (CanonicalGodotNames.TryGetValue(n, out string? canonical))
            return canonical;

        // Host fallback for extended Godot keys (e.g. F13..F35, Menu, Media*).
        if (resolveHostKey?.Invoke(n) is { Length: > 0 } resolved)
            return resolved;

        // JOY1..JOY12 and anything unknown: skip.
        return null;
    }

    /// <summary>
    /// The DarkPlaces engine name of a bind-table key (<c>w</c>, <c>,</c>, <c>SEMICOLON</c>, <c>BACKQUOTE</c>,
    /// <c>UPARROW</c>, <c>MOUSE1</c>) — the reverse of <see cref="TranslateEngineKey"/>. Letters are lower-case,
    /// matching DarkPlaces <c>Key_KeynumToString</c>.
    /// </summary>
    public static string EngineKeyName(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return "";
        if (key.Length == 1)
        {
            char c = key[0];
            if (char.IsLetter(c))
                return char.ToLowerInvariant(c).ToString();
            if (PunctuationToGodot.TryGetValue(c, out string? punct) && GodotToEngine.TryGetValue(punct, out string? eng))
                return eng;
            return key;
        }
        if (GodotToEngine.TryGetValue(key, out string? engine))
            return engine;
        return key;
    }
}
