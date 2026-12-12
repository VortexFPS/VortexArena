namespace VortexArena.Formats.Vmap;

/// <summary>The visual role of one parsed input-hint token.</summary>
public enum GlyphKind
{
    /// <summary>A keyboard keycap badge (e.g. <c>Tab</c>, <c>Ctrl</c>, <c>1</c>, or unbound <c>--</c>).</summary>
    KeyCap,

    /// <summary>A mini mouse silhouette highlighting a button, wheel, or pointer movement.</summary>
    MouseButton,

    /// <summary>A subtle inline connector or gesture prefix (e.g. <c>+</c>, <c>Hold</c>, <c>Tap</c>).</summary>
    Separator,
}

/// <summary>Which mouse affordance a <see cref="GlyphKind.MouseButton"/> glyph highlights.</summary>
public enum MouseGlyphKind
{
    None,
    Left,
    Right,
    Middle,
    Wheel,
    WheelUp,
    WheelDown,
    Move,
}

/// <summary>
/// One normalized token inside an editor input hint (backlog H1).
/// Produced by <see cref="EditorGlyphParser.Parse"/> and rendered by <c>EditorInputCombo</c>.
/// </summary>
public readonly record struct EditorInputGlyph(
    GlyphKind Kind,
    string Label,
    MouseGlyphKind Mouse = MouseGlyphKind.None,
    bool IsUnbound = false)
{
    /// <summary>Create a keyboard keycap token.</summary>
    public static EditorInputGlyph Key(string label, bool isUnbound = false)
        => new(GlyphKind.KeyCap, label, MouseGlyphKind.None, isUnbound);

    /// <summary>Create a mouse-button or scroll-wheel glyph token.</summary>
    public static EditorInputGlyph MouseGlyph(MouseGlyphKind mouse, string label)
        => new(GlyphKind.MouseButton, label, mouse, IsUnbound: false);

    /// <summary>Create an inline separator or gesture prefix token (e.g. <c>+</c>, <c>Hold</c>).</summary>
    public static EditorInputGlyph Sep(string label = "+")
        => new(GlyphKind.Separator, label, MouseGlyphKind.None, IsUnbound: false);
}

/// <summary>
/// Parses human-readable shortcut specs and live <c>EditorBinds.KeyLabel</c> strings (e.g. <c>"1"</c>,
/// <c>"Ctrl+Z"</c>, <c>"Shift+LMB"</c>, <c>"Hold Q"</c>, <c>"[g]"</c>, <c>"[--]"</c>) into structured
/// <see cref="EditorInputGlyph"/> tokens for keycap and mouse-icon rendering.
/// </summary>
public static class EditorGlyphParser
{
    /// <summary>Displayed label when a command has no key bound.</summary>
    public const string UnboundLabel = "--";

    private static readonly string[] GesturePrefixes = { "Hold", "Tap", "Drag", "Double" };

    /// <summary>
    /// Parse a key/mouse specification into ordered display tokens.
    /// Returns an empty list for null or whitespace-only input.
    /// </summary>
    public static IReadOnlyList<EditorInputGlyph> Parse(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return Array.Empty<EditorInputGlyph>();

        string trimmed = StripOuterBrackets(spec.Trim());
        if (trimmed.Length == 0)
            return Array.Empty<EditorInputGlyph>();

        // Special case: a bare "+" key (or "[+]") is a literal plus keycap, not a combo separator.
        if (trimmed == "+")
            return new[] { EditorInputGlyph.Key("+") };

        List<string> parts = SplitComboParts(trimmed);
        if (parts.Count == 0)
            return Array.Empty<EditorInputGlyph>();

        var result = new List<EditorInputGlyph>(parts.Count * 2);
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
                result.Add(EditorInputGlyph.Sep("+"));

            AppendPart(result, parts[i]);
        }
        return result;
    }

    /// <summary>
    /// Normalize a single raw key or <c>EditorBinds.KeyLabel</c> string (such as <c>"[g]"</c>, <c>"[--]"</c>,
    /// <c>"Escape"</c>, <c>"MOUSE1"</c>) for display inside a keycap badge.
    /// </summary>
    public static string FormatKeyLabel(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
            return UnboundLabel;

        string token = StripOuterBrackets(rawKey.Trim());
        if (token.Length == 0 || IsUnboundToken(token))
            return UnboundLabel;

        if (TryParseMouseToken(token, out _, out string mouseLabel))
            return mouseLabel;

        return NormalizeKeyName(token);
    }

    /// <summary>True when <paramref name="rawKey"/> represents an unbound key slot (empty, <c>--</c>, or <c>[--]</c>).</summary>
    public static bool IsUnbound(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
            return true;

        string token = StripOuterBrackets(rawKey.Trim());
        return token.Length == 0 || IsUnboundToken(token);
    }

    /// <summary>Try to recognize a mouse button/wheel token (LMB, MOUSE1, RMB, Wheel, MWHEELUP, etc.).</summary>
    public static bool TryParseMouseToken(string token, out MouseGlyphKind mouse, out string label)
    {
        switch (token.ToLowerInvariant())
        {
            case "lmb":
            case "mouse1":
            case "leftmouse":
            case "leftclick":
                mouse = MouseGlyphKind.Left;
                label = "LMB";
                return true;

            case "rmb":
            case "mouse2":
            case "rightmouse":
            case "rightclick":
                mouse = MouseGlyphKind.Right;
                label = "RMB";
                return true;

            case "mmb":
            case "mouse3":
            case "middlemouse":
            case "middleclick":
                mouse = MouseGlyphKind.Middle;
                label = "MMB";
                return true;

            case "wheel":
            case "mwheel":
            case "scroll":
                mouse = MouseGlyphKind.Wheel;
                label = "Wheel";
                return true;

            case "wheelup":
            case "mwheelup":
            case "scrollup":
                mouse = MouseGlyphKind.WheelUp;
                label = "Wheel\u2191";
                return true;

            case "wheeldown":
            case "mwheeldown":
            case "scrolldown":
                mouse = MouseGlyphKind.WheelDown;
                label = "Wheel\u2193";
                return true;

            case "mousemove":
            case "mmove":
                mouse = MouseGlyphKind.Move;
                label = "Move";
                return true;

            default:
                mouse = MouseGlyphKind.None;
                label = string.Empty;
                return false;
        }
    }

    private static void AppendPart(List<EditorInputGlyph> target, string rawPart)
    {
        string part = StripOuterBrackets(rawPart.Trim());
        if (part.Length == 0)
            return;

        // Gesture prefixes like "Hold Q" or "Hold RMB" render as a subtle word prefix + the actual glyph.
        foreach (string prefix in GesturePrefixes)
        {
            if (part.Length > prefix.Length + 1
                && part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && char.IsWhiteSpace(part[prefix.Length]))
            {
                string rest = StripOuterBrackets(part[(prefix.Length + 1)..].Trim());
                if (rest.Length > 0)
                {
                    target.Add(EditorInputGlyph.Sep(prefix));
                    AppendToken(target, rest);
                    return;
                }
            }
        }

        AppendToken(target, part);
    }

    private static void AppendToken(List<EditorInputGlyph> target, string token)
    {
        if (IsUnboundToken(token))
        {
            target.Add(EditorInputGlyph.Key(UnboundLabel, isUnbound: true));
            return;
        }

        if (TryParseMouseToken(token, out MouseGlyphKind mouse, out string mouseLabel))
        {
            target.Add(EditorInputGlyph.MouseGlyph(mouse, mouseLabel));
            return;
        }

        target.Add(EditorInputGlyph.Key(NormalizeKeyName(token)));
    }

    private static List<string> SplitComboParts(string spec)
    {
        var parts = new List<string>(4);
        int start = 0;

        for (int i = 0; i < spec.Length; i++)
        {
            if (spec[i] != '+')
                continue;

            // Preserve a literal "+" token at the tail (e.g. "Ctrl++") or standalone after a separator.
            if (i == start)
                continue;

            string segment = spec[start..i].Trim();
            if (segment.Length > 0)
                parts.Add(segment);

            start = i + 1;
        }

        if (start < spec.Length)
        {
            string tail = spec[start..].Trim();
            if (tail.Length > 0)
                parts.Add(tail);
        }

        return parts;
    }

    private static string StripOuterBrackets(string text)
    {
        // Only strip when one balanced bracket pair wraps the whole token (so "[g]" -> "g",
        // "[--]" -> "--", while "[a]+[b]" is kept intact for combo splitting first).
        while (text.Length >= 2 && text[0] == '[' && text[^1] == ']')
        {
            int depth = 0;
            bool wrapsAll = true;
            for (int i = 0; i < text.Length - 1; i++)
            {
                if (text[i] == '[') depth++;
                else if (text[i] == ']') depth--;

                if (depth == 0)
                {
                    wrapsAll = false;
                    break;
                }
            }
            if (!wrapsAll)
                break;

            text = text[1..^1].Trim();
        }
        return text;
    }

    private static bool IsUnboundToken(string token)
        => token == UnboundLabel
           || token.Equals("unbound", StringComparison.OrdinalIgnoreCase)
           || token.Equals("none", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeKeyName(string token)
    {
        if (token.Length == 1)
            return char.IsLetter(token[0]) ? char.ToUpperInvariant(token[0]).ToString() : token;

        string lower = token.ToLowerInvariant();
        switch (lower)
        {
            case "tab": return "Tab";
            case "escape":
            case "esc": return "Esc";
            case "delete":
            case "del": return "Del";
            case "backspace":
            case "bksp": return "Bksp";
            case "space":
            case "spacebar": return "Space";
            case "enter":
            case "return":
            case "kp_enter":
            case "kpenter": return "Enter";
            case "shift":
            case "lshift":
            case "rshift": return "Shift";
            case "ctrl":
            case "control":
            case "lctrl":
            case "rctrl": return "Ctrl";
            case "alt":
            case "lalt":
            case "ralt": return "Alt";
            case "uparrow":
            case "up": return "Up";
            case "downarrow":
            case "down": return "Down";
            case "leftarrow":
            case "left": return "Left";
            case "rightarrow":
            case "right": return "Right";
            case "pgup":
            case "pageup": return "PgUp";
            case "pgdn":
            case "pagedown": return "PgDn";
            case "home": return "Home";
            case "end": return "End";
            case "ins":
            case "insert": return "Ins";
            case "quoteleft":
            case "grave":
            case "tilde": return "`";
            case "bracketleft": return "[";
            case "bracketright": return "]";
            case "minus": return "-";
            case "equal": return "=";
            case "mouse4": return "M4";
            case "mouse5": return "M5";
        }

        // Function keys F1..F24
        if (lower.Length is 2 or 3 && lower[0] == 'f' && int.TryParse(lower.AsSpan(1), out int fn) && fn is >= 1 and <= 24)
            return $"F{fn}";

        // Numpad digits KP0..KP9 / KP_0..KP_9
        if (lower.StartsWith("kp_", StringComparison.Ordinal) && lower.Length == 4 && char.IsDigit(lower[3]))
            return $"Num{lower[3]}";
        if (lower.StartsWith("kp", StringComparison.Ordinal) && lower.Length == 3 && char.IsDigit(lower[2]))
            return $"Num{lower[2]}";

        return token;
    }
}
