using System;
using System.Collections.Generic;
using System.Text;

namespace VortexArena.Engine.Console;

/// <summary>Marks the searched words in a console line that is already Godot BBCode.</summary>
public static class ConsoleLineMarkup
{
    private const string Open = "[bgcolor=#2f6fb5]", Close = "[/bgcolor]";
    private const string EscapedBracket = "[lb]";

    /// <summary>
    /// <paramref name="bbcode"/> with every occurrence of <paramref name="words"/> in its visible text given a
    /// background. Tags inside a match are stepped around, because Godot needs tags to close in order.
    /// </summary>
    public static string Highlight(string bbcode, IReadOnlyList<string> words)
    {
        if (string.IsNullOrEmpty(bbcode) || words.Count == 0)
            return bbcode ?? "";

        // Split into pieces: a tag (no visible character), or one visible character.
        var visible = new StringBuilder(bbcode.Length);
        for (int i = 0; i < bbcode.Length;)
        {
            int length = PieceLength(bbcode, i, out char shown);
            if (shown != '\0')
                visible.Append(shown);
            i += length;
        }

        string plain = visible.ToString();
        bool[]? lit = null;
        foreach (string word in words)
        {
            if (word.Length == 0)
                continue;
            for (int at = plain.IndexOf(word, StringComparison.OrdinalIgnoreCase); at >= 0;
                 at = plain.IndexOf(word, at + word.Length, StringComparison.OrdinalIgnoreCase))
            {
                lit ??= new bool[plain.Length];
                Array.Fill(lit, true, at, word.Length);
            }
        }
        if (lit is null)
            return bbcode;

        var sb = new StringBuilder(bbcode.Length + 64);
        bool open = false;
        int index = 0;
        for (int i = 0; i < bbcode.Length;)
        {
            int length = PieceLength(bbcode, i, out char shown);
            bool want = shown != '\0' && shown != '\n' && lit[index];
            if (want != open)
                sb.Append(want ? Open : Close);
            open = want;
            sb.Append(bbcode, i, length);
            if (shown != '\0')
                index++;
            i += length;
        }
        if (open)
            sb.Append(Close);
        return sb.ToString();
    }

    /// <summary>The length of the tag or character at <paramref name="at"/>; <paramref name="shown"/> is the
    /// character it displays, or NUL for a tag.</summary>
    private static int PieceLength(string text, int at, out char shown)
    {
        shown = text[at];
        if (shown != '[')
            return 1;
        if (string.CompareOrdinal(text, at, EscapedBracket, 0, EscapedBracket.Length) == 0)
            return EscapedBracket.Length;
        int end = text.IndexOf(']', at);
        if (end < 0)
            return 1;
        shown = '\0';
        return end - at + 1;
    }
}
