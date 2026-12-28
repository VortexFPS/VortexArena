using System;
using System.Collections.Generic;
using System.Text;

namespace VortexArena.Engine.Console;

/// <summary>Result of parsing DarkPlaces / Xonotic chat control prefixes off a raw server print line.</summary>
public readonly record struct ParsedChatMessage(
    string Text,
    bool PlaySound,
    bool IsTeamChat,
    bool IsChatMask);

/// <summary>
/// One rendered piece of a live chat prompt line: either colored message text or a raw Xonotic color tag
/// temporarily revealed because the caret is touching or inside it.
/// </summary>
public readonly record struct ChatInputSegment(
    string Text,
    string ColorTag,
    bool IsRevealedTag);

/// <summary>
/// Pure Godot-free chat message parser and color-preserving word wrapper matching DarkPlaces
/// (<c>console.c</c> <c>Con_Print</c> / <c>Con_DrawNotifyRect</c>) and Xonotic (<c>server/chat.qc</c>).
/// </summary>
public static class ChatFormatting
{
    public const string DefaultContinuationPrefix = "^3 ... ";
    public const int DefaultTeamMaskChar = 40; // '(' — DP con_chatsound_team_mask

    /// <summary>
    /// Parse DarkPlaces control markers (<c>\x01</c> chat sound, <c>\x01\x0d</c> team/private chat sound,
    /// <c>\x02</c> sound+chat, <c>\x03</c> silent chat mask) and strip control bytes so they never render as
    /// stray glyphs in the chat panel or console.
    /// </summary>
    public static ParsedChatMessage ParseMessage(string? raw, int teamMaskChar = DefaultTeamMaskChar)
    {
        if (string.IsNullOrEmpty(raw))
            return new ParsedChatMessage("", false, false, false);

        bool playSound = false;
        bool isTeamChat = false;
        bool isChatMask = false;

        int i = 0;
        if (raw[0] == '\x01')
        {
            playSound = true;
            isChatMask = true;
            i = 1;
            if (i < raw.Length && raw[i] == '\r')
            {
                isTeamChat = true;
                i++;
            }
        }
        else if (raw[0] == '\x02')
        {
            playSound = true;
            isChatMask = true;
            i = 1;
        }
        else if (raw[0] == '\x03')
        {
            isChatMask = true;
            i = 1;
        }

        // Strip any remaining chat control characters (\x01, \x02, \x03, \r) while keeping visible text + color codes.
        StringBuilder? sb = null;
        int start = i;
        for (int j = i; j < raw.Length; j++)
        {
            char c = raw[j];
            if (c is '\x01' or '\x02' or '\x03' or '\r')
            {
                if (sb is null)
                {
                    sb = new StringBuilder(raw.Length - start);
                    sb.Append(raw, start, j - start);
                }
                continue;
            }
            sb?.Append(c);
        }

        string cleaned = sb is not null ? sb.ToString() : (start == 0 ? raw : raw[start..]);

        // DarkPlaces con_chatsound_team_mask fallback:
        // - Control-byte masks (< 32, e.g. 13 = '\r') match only the raw control byte right after \x01.
        // - The default '(' (40) matches classic parenthesized team-chat headers like "(Alice) hi" or
        //   "^4(^7Cara^4) ^7on left", while refusing public `say` lines whose sender name or server tag
        //   happens to start with '(' (e.g. "^3(1)Player^7: hi", "^7(clan)Alice^7: hi", "^0(SPEC) ^3Bob^7: hi").
        // - Other printable custom masks (e.g. '[' = 91) match the first visible character.
        if (playSound && !isTeamChat && raw[0] == '\x01' && teamMaskChar > 0)
        {
            if (teamMaskChar < 32)
            {
                if (raw.Length > 1 && raw[1] == (char)teamMaskChar)
                    isTeamChat = true;
            }
            else if (teamMaskChar == DefaultTeamMaskChar)
            {
                if (IsParenthesizedTeamChat(cleaned))
                    isTeamChat = true;
            }
            else
            {
                char first = FirstVisibleChar(cleaned);
                if (first == (char)teamMaskChar)
                    isTeamChat = true;
            }
        }

        return new ParsedChatMessage(cleaned, playSound, isTeamChat, isChatMask);
    }

    /// <summary>
    /// True when <paramref name="cleaned"/> has the classic parenthesized team-chat shape
    /// (<c>(Sender) message</c>, optionally color-tagged) rather than a public <c>say</c> line whose
    /// sender name or prefix happens to begin with <c>'('</c> (such as <c>(1)Player: hi</c>,
    /// <c>(Alice): hi</c>, or <c>^0(SPEC) ^3Alice^7: hi</c>).
    /// </summary>
    private static bool IsParenthesizedTeamChat(string cleaned)
    {
        string plain = StripColorCodes(cleaned);
        if (plain.Length < 3 || plain[0] != '(')
            return false;

        int close = plain.IndexOf(')', 1);
        if (close <= 1)
            return false;

        // Public say with a parenthesized name or prefix like "(1)Player: hi" or "(Alice): hi" has
        // non-whitespace (more name characters or ':') immediately after ')'. Classic team chat has
        // "(Sender) message" (a space or end of string right after ')').
        if (close + 1 < plain.Length && plain[close + 1] != ' ')
            return false;

        // Xonotic public `say` with a parenthesized server tag like "^0(SPEC) ^3Alice^7: hi" carries
        // Xonotic's signature "^7: " sender/message separator after the closing paren.
        int rawClose = cleaned.IndexOf(')');
        if (rawClose >= 0 && cleaned.IndexOf("^7: ", rawClose + 1, StringComparison.Ordinal) >= 0)
            return false;

        return true;
    }

    /// <summary>
    /// A raw server print as the console shows it: control bytes removed and, when it is chat, its plain white
    /// text (<c>^7</c>) turned cyan so that conversation stands out from the log around it. Colours the player
    /// chose are left alone.
    /// </summary>
    public static string ToConsoleLine(string? raw)
    {
        ParsedChatMessage message = ParseMessage(raw);
        if (!message.IsChatMask || message.Text.Length == 0)
            return message.Text;

        var sb = new StringBuilder("^5", message.Text.Length + 2);
        for (int i = 0; i < message.Text.Length; i++)
        {
            char c = message.Text[i];
            sb.Append(c);
            if (c != '^' || i + 1 >= message.Text.Length)
                continue;
            char code = message.Text[++i];      // taken together, so the second ^ of an escaped "^^" starts nothing
            sb.Append(code == '7' ? '5' : code);
        }
        return sb.ToString();
    }

    /// <summary>Strip Xonotic / DarkPlaces color tags (<c>^0..^9</c>, <c>^xRGB</c>, <c>^F1..^F4</c>, <c>^K1..^K3</c>,
    /// <c>^BG</c>, <c>^N</c>, <c>^BOLD</c>, and <c>^^</c> -> <c>^</c>) for measuring or prefix matching.</summary>
    public static string StripColorCodes(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        if (text.IndexOf('^') < 0)
            return text;

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '^' && TryConsumeColorTag(text, i, out int tagLen, out bool isEscapedCaret))
            {
                if (isEscapedCaret)
                    sb.Append('^');
                i += tagLen - 1;
                continue;
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Wrap a color-coded chat line to fit within <paramref name="maxWidth"/> pixels using
    /// <paramref name="measure"/> (which receives color-stripped plain text). Continuation rows begin with
    /// <paramref name="continuationPrefix"/> followed by the active color tag carried from the previous row.
    /// </summary>
    public static List<string> WrapColorCodedLines(
        string? text,
        float maxWidth,
        Func<string, float> measure,
        string continuationPrefix = DefaultContinuationPrefix)
    {
        var result = new List<string>();
        if (string.IsNullOrEmpty(text))
            return result;

        if (maxWidth <= 1f || measure is null)
        {
            result.Add(text);
            return result;
        }

        string plainFull = StripColorCodes(text);
        if (measure(plainFull) <= maxWidth)
        {
            result.Add(text);
            return result;
        }

        string contPlain = StripColorCodes(continuationPrefix);
        float contW = measure(contPlain);
        // If panel is so narrow that even the continuation prefix eats >= 50% of width, omit the prefix.
        bool useContPrefix = !string.IsNullOrEmpty(continuationPrefix) && contW < maxWidth * 0.5f;

        // Parse into atomic steps: (raw substring, plain character or empty if pure color tag, active color after).
        int pos = 0;
        string activeColor = "^7";
        bool firstRow = true;

        while (pos < text.Length)
        {
            string rowPrefix = firstRow ? "" : (useContPrefix ? continuationPrefix + activeColor : activeColor);
            float avail = firstRow ? maxWidth : MathF.Max(1f, maxWidth - (useContPrefix ? contW : 0f));

            var plainRow = new StringBuilder();
            int rowStart = pos;
            int lastSpaceEnd = -1;
            int lastSpacePlainLen = 0;
            string colorAtSpace = activeColor;

            int scan = pos;
            string scanColor = activeColor;
            bool overflowed = false;

            while (scan < text.Length)
            {
                if (text[scan] == '^' && TryConsumeColorTag(text, scan, out int tagLen, out bool isEscapedCaret))
                {
                    if (isEscapedCaret)
                    {
                        plainRow.Append('^');
                        if (measure(plainRow.ToString()) > avail && plainRow.Length > 1)
                        {
                            overflowed = true;
                            break;
                        }
                    }
                    else
                    {
                        string tag = text.Substring(scan, tagLen);
                        if (!tag.Equals("^BOLD", StringComparison.Ordinal))
                            scanColor = tag;
                    }
                    scan += tagLen;
                    continue;
                }

                char ch = text[scan];
                plainRow.Append(ch);
                float w = measure(plainRow.ToString());
                if (w > avail)
                {
                    // Always make forward progress of at least 1 visible character per row.
                    if (plainRow.Length <= 1)
                    {
                        scan++;
                    }
                    overflowed = true;
                    break;
                }

                scan++;
                if (ch == ' ' || ch == '\t')
                {
                    lastSpaceEnd = scan;
                    lastSpacePlainLen = plainRow.Length;
                    colorAtSpace = scanColor;
                }
            }

            int cut;
            string nextColor;
            if (!overflowed)
            {
                cut = text.Length;
                nextColor = scanColor;
            }
            else if (lastSpaceEnd > rowStart && lastSpacePlainLen > 0)
            {
                cut = lastSpaceEnd;
                nextColor = colorAtSpace;
            }
            else
            {
                cut = Math.Max(rowStart + 1, scan);
                nextColor = scanColor;
            }

            string slice = text.Substring(rowStart, cut - rowStart);
            if (overflowed && lastSpaceEnd == cut)
                slice = slice.TrimEnd(' ', '\t');

            result.Add(rowPrefix + slice);
            pos = cut;
            // Trim leading spaces on wrapped continuation rows so text aligns neatly right after "... ".
            while (pos < text.Length && text[pos] == ' ')
                pos++;
            activeColor = nextColor;
            firstRow = false;
        }

        return result;
    }

    /// <summary>
    /// Build a live color-coded preview of a chat input buffer while revealing any Xonotic color tag
    /// (<c>^0..^9</c>, <c>^xRGB</c>, <c>^F1..^F4</c>, <c>^^</c>, etc.) that the caret is currently inside
    /// or adjacent to, so players see live colors and can still edit/backspace tags effortlessly.
    /// Outputs <paramref name="displayCaretOffset"/> as the character index inside the concatenated segment texts.
    /// </summary>
    public static List<ChatInputSegment> BuildPromptPreview(string? text, int caret, out int displayCaretOffset)
    {
        var segments = new List<ChatInputSegment>();
        if (string.IsNullOrEmpty(text))
        {
            displayCaretOffset = 0;
            return segments;
        }

        int clampedCaret = Math.Clamp(caret, 0, text.Length);
        string activeColor = "";
        int visOffset = 0;
        int caretOut = -1;
        var plain = new StringBuilder();

        void FlushPlain()
        {
            if (plain.Length == 0) return;
            segments.Add(new ChatInputSegment(plain.ToString(), activeColor, IsRevealedTag: false));
            plain.Clear();
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '^' && TryConsumeColorTag(text, i, out int tagLen, out bool isEscapedCaret))
            {
                int tagStart = i;
                int tagEnd = i + tagLen;
                string rawTag = text.Substring(tagStart, tagLen);
                bool touchesCaret = clampedCaret >= tagStart && clampedCaret <= tagEnd;

                if (touchesCaret)
                {
                    FlushPlain();
                    if (caretOut < 0)
                        caretOut = visOffset + (clampedCaret - tagStart);
                    segments.Add(new ChatInputSegment(rawTag, isEscapedCaret ? activeColor : rawTag, IsRevealedTag: true));
                    visOffset += tagLen;
                    if (!isEscapedCaret && !rawTag.Equals("^BOLD", StringComparison.Ordinal))
                        activeColor = rawTag;
                }
                else if (isEscapedCaret)
                {
                    plain.Append('^');
                    visOffset++;
                }
                else if (!rawTag.Equals("^BOLD", StringComparison.Ordinal))
                {
                    FlushPlain();
                    activeColor = rawTag;
                }

                i += tagLen - 1;
                continue;
            }

            if (caretOut < 0 && i == clampedCaret)
                caretOut = visOffset;

            plain.Append(text[i]);
            visOffset++;
        }

        FlushPlain();
        displayCaretOffset = caretOut >= 0 ? caretOut : visOffset;
        return segments;
    }

    /// <summary>Return the first non-whitespace, non-color-tag visible character, or '\0' if none.</summary>
    public static char FirstVisibleChar(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '^' && TryConsumeColorTag(text, i, out int tagLen, out bool isEscapedCaret))
            {
                if (isEscapedCaret) return '^';
                i += tagLen - 1;
                continue;
            }
            return text[i];
        }
        return '\0';
    }

    internal static bool TryConsumeColorTag(string s, int index, out int length, out bool isEscapedCaret)
    {
        length = 0;
        isEscapedCaret = false;
        if (index + 1 >= s.Length || s[index] != '^')
            return false;

        char next = s[index + 1];
        if (next == '^')
        {
            length = 2;
            isEscapedCaret = true;
            return true;
        }
        if (next is >= '0' and <= '9')
        {
            length = 2;
            return true;
        }
        if (next == 'N')
        {
            length = 2;
            return true;
        }
        if ((next == 'x' || next == 'X') && index + 4 < s.Length
            && IsHex(s[index + 2]) && IsHex(s[index + 3]) && IsHex(s[index + 4]))
        {
            length = 5;
            return true;
        }
        if (next == 'F' && index + 2 < s.Length && s[index + 2] is >= '1' and <= '4')
        {
            length = 3;
            return true;
        }
        if (next == 'K' && index + 2 < s.Length && s[index + 2] is >= '1' and <= '3')
        {
            length = 3;
            return true;
        }
        if (next == 'B' && index + 2 < s.Length && s[index + 2] == 'G')
        {
            length = 3;
            return true;
        }
        if (next == 'B' && index + 4 < s.Length && s.AsSpan(index, 5).SequenceEqual("^BOLD"))
        {
            length = 5;
            return true;
        }
        return false;
    }

    private static bool IsHex(char c) =>
        (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}
