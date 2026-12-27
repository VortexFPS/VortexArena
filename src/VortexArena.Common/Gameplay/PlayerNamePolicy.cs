using System;
using System.Globalization;
using System.Text;

namespace VortexArena.Common.Gameplay;

/// <summary>Result of validating a candidate player name against <see cref="PlayerNamePolicy"/>.</summary>
public readonly record struct PlayerNameValidationResult(
    bool IsValid,
    string Sanitized,
    string VisiblePlainText,
    int ReadableCount,
    bool HadDisallowedChars,
    string? ErrorReason);

/// <summary>
/// Shared player-name sanitization and validation policy (used by Player Setup UI, client handshake,
/// server <c>ClientConnect</c>, and the live <c>name</c> command).
///
/// <para>Rules:</para>
/// <list type="bullet">
///   <item>Quake/Xonotic color codes (<c>^0</c>–<c>^9</c>, <c>^xRGB</c>, <c>^^</c>) are preserved in the
///         sanitized name, but stripped when measuring visible and readable length.</item>
///   <item>Control characters, zero-width / format / bidi overrides, variation selectors, combining marks
///         (Zalgo / keycap combiners), private-use glyphs (including Quake/Xonotic icon PUA glyphs), and
///         emojis / pictographs / dingbats / other symbol blocks are disallowed and stripped.</item>
///   <item>Consecutive whitespace (including non-ASCII spaces) is collapsed to a single ASCII space and
///         trimmed at both ends.</item>
///   <item>A valid name must contain at least <see cref="MinReadableLength"/> readable letters or digits
///         (basic punctuation such as <c>[BOT]</c>, <c>-</c>, <c>_</c>, <c>.</c> is allowed but does not
///         count toward readable length), and fit within <see cref="MaxVisibleLength"/> visible characters
///         and <see cref="MaxRawLength"/> raw characters.</item>
/// </list>
/// </summary>
public static class PlayerNamePolicy
{
    public const int MinReadableLength = 3;
    public const int MaxVisibleLength = 32;
    public const int MaxRawLength = 64;
    public const string DefaultFallbackName = "Player";

    /// <summary>
    /// Validate <paramref name="rawName"/> and return both the validation verdict (with a clear user-facing
    /// <see cref="PlayerNameValidationResult.ErrorReason"/> when invalid) and the cleaned
    /// <see cref="PlayerNameValidationResult.Sanitized"/> form.
    /// </summary>
    public static PlayerNameValidationResult Validate(string? rawName, int minReadableLength = MinReadableLength)
    {
        int minLen = System.Math.Max(1, minReadableLength);
        if (string.IsNullOrEmpty(rawName))
        {
            return new PlayerNameValidationResult(
                IsValid: false,
                Sanitized: "",
                VisiblePlainText: "",
                ReadableCount: 0,
                HadDisallowedChars: false,
                ErrorReason: $"Name must have at least {minLen} readable letters or numbers.");
        }

        var rawOut = new StringBuilder(System.Math.Min(rawName.Length, MaxRawLength));
        var visibleOut = new StringBuilder(System.Math.Min(rawName.Length, MaxVisibleLength));
        bool hadDisallowed = false;
        bool pendingSpace = false;
        bool seenVisible = false;
        int readableCount = 0;

        // Buffer color codes seen while trimming leading/inter-word spaces so trailing/leading whitespace
        // does not get stranded ahead of text and we never split a ^xRGB code at MaxRawLength.
        var pendingColors = new StringBuilder(16);

        void FlushPendingSpaceAndColors()
        {
            if (pendingSpace && seenVisible)
            {
                if (visibleOut.Length < MaxVisibleLength && rawOut.Length + 1 <= MaxRawLength)
                {
                    rawOut.Append(' ');
                    visibleOut.Append(' ');
                }
                pendingSpace = false;
            }
            if (pendingColors.Length > 0)
            {
                if (rawOut.Length + pendingColors.Length <= MaxRawLength)
                    rawOut.Append(pendingColors);
                pendingColors.Clear();
            }
        }

        int i = 0;
        int len = rawName.Length;
        while (i < len)
        {
            // Recognize Xonotic color codes: ^^ (literal caret), ^0..^9, ^xRGB.
            if (rawName[i] == '^' && i + 1 < len)
            {
                char next = rawName[i + 1];
                if (next == '^')
                {
                    // Escaped literal '^' (allowed punctuation, not counted as readable letter/digit).
                    if (visibleOut.Length < MaxVisibleLength)
                    {
                        FlushPendingSpaceAndColors();
                        if (rawOut.Length + 2 <= MaxRawLength)
                        {
                            rawOut.Append("^^");
                            visibleOut.Append('^');
                            seenVisible = true;
                        }
                    }
                    i += 2;
                    continue;
                }
                if (next is >= '0' and <= '9')
                {
                    pendingColors.Append('^').Append(next);
                    i += 2;
                    continue;
                }
                if ((next == 'x' || next == 'X') && i + 4 < len
                    && IsHex(rawName[i + 2]) && IsHex(rawName[i + 3]) && IsHex(rawName[i + 4]))
                {
                    pendingColors.Append(rawName, i, 5);
                    i += 5;
                    continue;
                }
            }

            if (!Rune.TryGetRuneAt(rawName, i, out Rune rune))
            {
                // Unpaired surrogate.
                hadDisallowed = true;
                i++;
                continue;
            }

            int utf16Len = rune.Utf16SequenceLength;
            i += utf16Len;

            if (IsDisallowedRune(rune))
            {
                hadDisallowed = true;
                continue;
            }

            if (Rune.IsWhiteSpace(rune))
            {
                // Reject control whitespace like \r \n \t as disallowed while collapsing spaces.
                if (rune.Value != ' ')
                    hadDisallowed = true;
                if (seenVisible)
                    pendingSpace = true;
                continue;
            }

            if (!IsAllowedVisibleRune(rune, out bool countsAsReadable))
            {
                hadDisallowed = true;
                continue;
            }

            if (visibleOut.Length >= MaxVisibleLength)
                continue;

            FlushPendingSpaceAndColors();

            if (rawOut.Length + utf16Len > MaxRawLength)
                break;

            rawOut.Append(rune.ToString());
            visibleOut.Append(rune.ToString());
            seenVisible = true;
            if (countsAsReadable)
                readableCount++;
        }

        string sanitized = rawOut.ToString().TrimEnd();
        string visible = visibleOut.ToString().Trim();

        // Drop a trailing bare '^' if one survived (would eat the next printed char in chat/scoreboard).
        if (sanitized.EndsWith('^') && !sanitized.EndsWith("^^", StringComparison.Ordinal))
        {
            sanitized = sanitized[..^1];
            if (visible.EndsWith('^'))
                visible = visible[..^1];
        }

        bool tooShort = readableCount < minLen;
        bool valid = !hadDisallowed && !tooShort && visible.Length > 0;
        string? error = null;
        if (!valid)
        {
            if (hadDisallowed && tooShort)
                error = $"Name must have at least {minLen} readable letters or numbers (emojis and special symbols are not allowed).";
            else if (hadDisallowed)
                error = "Emojis, special symbols, and invisible characters are not allowed in player names.";
            else
                error = $"Name must have at least {minLen} readable letters or numbers.";
        }

        return new PlayerNameValidationResult(
            IsValid: valid,
            Sanitized: sanitized,
            VisiblePlainText: visible,
            ReadableCount: readableCount,
            HadDisallowedChars: hadDisallowed,
            ErrorReason: error);
    }

    /// <summary>Strip all disallowed characters/emojis/controls/extra whitespace while keeping valid color codes.</summary>
    public static string Sanitize(string? rawName) => Validate(rawName).Sanitized;

    /// <summary>
    /// Return a valid, readable player name: uses the sanitized form of <paramref name="rawName"/> when it
    /// contains at least <paramref name="minReadableLength"/> readable letters/digits, otherwise returns
    /// <paramref name="fallback"/> (default <c>"Player"</c>).
    /// </summary>
    public static string EnsureValid(
        string? rawName,
        string fallback = DefaultFallbackName,
        int minReadableLength = MinReadableLength)
    {
        PlayerNameValidationResult res = Validate(rawName, minReadableLength);
        if (res.ReadableCount >= System.Math.Max(1, minReadableLength) && res.Sanitized.Length > 0)
            return res.Sanitized;
        return string.IsNullOrWhiteSpace(fallback) ? DefaultFallbackName : fallback;
    }

    /// <summary>
    /// True if <paramref name="rune"/> is an emoji, pictograph, dingbat, symbol, combining mark, private-use
    /// glyph, variation selector, control character, or invisible/format character.
    /// </summary>
    public static bool IsDisallowedRune(Rune rune)
    {
        int cp = rune.Value;

        // C0/C1 control chars (allow space 0x20; \r \n \t handled as control).
        if (cp < 0x20 || (cp >= 0x7F && cp <= 0x9F))
            return true;

        // Supplementary-plane emojis, pictographs, regional flags, skin-tone modifiers, tag chars, PUA planes.
        if (cp >= 0x1F000)
            return true;

        // Variation selectors (U+FE00..U+FE0F) and combining enclosing keycap (U+20E3).
        if ((cp >= 0xFE00 && cp <= 0xFE0F) || cp == 0x20E3)
            return true;

        // Common BMP emoji / dingbat / arrow / box / geometric / technical / enclosed symbol blocks.
        if ((cp >= 0x2190 && cp <= 0x2BFF) // Arrows, Math/Tech/Box/Geometric/Misc Symbols/Dingbats
            || (cp >= 0x3200 && cp <= 0x33FF) // Enclosed CJK / compatibility symbols
            || cp == 0x00A9 || cp == 0x00AE || cp == 0x2122) // © ® ™
            return true;

        UnicodeCategory cat = Rune.GetUnicodeCategory(rune);
        return cat is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.PrivateUse
            or UnicodeCategory.Surrogate
            or UnicodeCategory.OtherNotAssigned
            or UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark
            or UnicodeCategory.OtherSymbol
            or UnicodeCategory.ModifierSymbol
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;
    }

    private static bool IsAllowedVisibleRune(Rune rune, out bool countsAsReadable)
    {
        int cp = rune.Value;

        // Standard readable letters and digits (ASCII + normal international letters/digits, e.g. Latin, Cyrillic, Greek, CJK).
        if (Rune.IsLetterOrDigit(rune))
        {
            // Exclude Mathematical Alphanumeric / stylized compatibility blocks (already >= 0x1D400 handled or halfwidth/fullwidth? Keep BMP letters/digits).
            if (cp >= 0x1D400 && cp <= 0x1D7FF)
            {
                countsAsReadable = false;
                return false;
            }
            countsAsReadable = true;
            return true;
        }

        // Standard printable ASCII punctuation / brackets / separators (allowed in tags like "[BOT]", "Mr. X", "a_b-c").
        if (cp >= 0x21 && cp <= 0x7E)
        {
            countsAsReadable = false;
            return true;
        }

        countsAsReadable = false;
        return false;
    }

    private static bool IsHex(char c) =>
        c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
}
