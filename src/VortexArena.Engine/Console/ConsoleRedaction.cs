using System;
using System.Text;

namespace VortexArena.Engine.Console;

/// <summary>
/// Hides the value typed for a private cvar (<c>rcon_password hunter2</c>) before the line is echoed. The echo
/// goes into the log buffer, and from there into Copy Log, <c>condump</c> and any bug report made from them.
/// </summary>
public static class ConsoleRedaction
{
    public const string Mask = "********";

    /// <summary>
    /// <paramref name="line"/> with everything after a private cvar's name masked, up to the next unquoted
    /// <c>;</c>. When the name is itself inside quotes (<c>bind x "rcon_password …"</c>) the rest of the line is
    /// masked: hiding too much is harmless. Returns the same string when there is nothing to hide.
    /// </summary>
    public static string Redact(string line, Func<string, bool> isPrivate)
    {
        if (string.IsNullOrEmpty(line))
            return line ?? "";

        StringBuilder? result = null;
        int copied = 0;
        int at = 0;
        while (at < line.Length)
        {
            int start = at;
            while (at < line.Length && !IsBreak(line[at]))
                at++;
            if (at > start && isPrivate(line[start..at]))
            {
                bool insideQuotes = line.AsSpan(0, at).Count('"') % 2 != 0;
                int end = insideQuotes ? line.Length : SegmentEnd(line, at);
                int value = at;
                while (value < end && (char.IsWhiteSpace(line[value]) || line[value] == '"'))
                    value++;
                if (value < end)
                {
                    result ??= new StringBuilder();
                    result.Append(line, copied, at - copied).Append(' ').Append(Mask);
                    copied = end;
                }
                at = end;
            }
            at++;
        }
        return result is null ? line : result.Append(line, copied, line.Length - copied).ToString();
    }

    private static bool IsBreak(char c) => char.IsWhiteSpace(c) || c is ';' or '"' or '\'';

    private static int SegmentEnd(string line, int from)
    {
        bool quoted = false;
        for (int i = from; i < line.Length; i++)
        {
            if (line[i] == '"')
                quoted = !quoted;
            else if (line[i] == ';' && !quoted)
                return i;
        }
        return line.Length;
    }
}
