using System;

namespace VortexArena.Engine.Console;

/// <summary>The shell-style line edits Godot's <c>LineEdit</c> has no key for. Pure: text and caret in, text and
/// caret out.</summary>
public static class ConsoleLineEditing
{
    /// <summary>Ctrl+W: delete the word before the caret, along with any spaces between the two.</summary>
    public static (string Text, int Caret) DeleteWordBack(string text, int caret)
    {
        text ??= "";
        caret = Math.Clamp(caret, 0, text.Length);
        int start = caret;
        while (start > 0 && char.IsWhiteSpace(text[start - 1]))
            start--;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]))
            start--;
        return (text.Remove(start, caret - start), start);
    }

    /// <summary>Ctrl+K: delete from the caret to the end of the line.</summary>
    public static (string Text, int Caret) KillToEnd(string text, int caret)
    {
        text ??= "";
        caret = Math.Clamp(caret, 0, text.Length);
        return (text[..caret], caret);
    }
}
