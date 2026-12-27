using System;

namespace VortexArena.Engine.Console;

/// <summary>
/// Scores how well a typed word fits a name, for the completion drawer. From best to worst: the name itself, a
/// prefix, the start of a word inside the name, anywhere inside the name, and last the typed letters spread
/// through the name in order (<c>crcol</c> finds <c>crosshair_color</c>).
/// </summary>
public static class FuzzyMatch
{
    /// <summary>No match.</summary>
    public const int None = 0;

    private const int Exact = 100_000, PrefixBase = 80_000, WordBase = 60_000, InsideBase = 40_000, SpreadBase = 20_000;

    /// <summary>Spread letters are only looked for from this many on: two letters fit nearly every name.</summary>
    public const int MinSpreadLength = 3;

    private const int MaxName = 256, MaxWord = 64;

    /// <summary>Higher is better; <see cref="None"/> when <paramref name="word"/> does not fit.</summary>
    public static int Score(string name, string word)
    {
        if (word.Length == 0)
            return 1;
        if (word.Length > name.Length || name.Length > MaxName || word.Length > MaxWord)
            return None;

        int at = BestIndex(name, word);
        if (at == 0)
            return name.Length == word.Length ? Exact : PrefixBase - name.Length;
        if (at > 0)
            return (IsWordStart(name, at) ? WordBase : InsideBase) - at * 4 - name.Length;
        return Spread(name, word, default);
    }

    /// <summary>Which characters of <paramref name="name"/> matched, ascending. Empty when nothing did.</summary>
    public static int[] Positions(string name, string word)
    {
        if (word.Length == 0 || word.Length > name.Length || name.Length > MaxName || word.Length > MaxWord)
            return Array.Empty<int>();
        int at = BestIndex(name, word);
        var positions = new int[word.Length];
        if (at >= 0)
        {
            for (int i = 0; i < positions.Length; i++)
                positions[i] = at + i;
            return positions;
        }
        return Spread(name, word, positions) == None ? Array.Empty<int>() : positions;
    }

    /// <summary>Where the word stands in the name, preferring the start of a word over an earlier place inside one.</summary>
    private static int BestIndex(string name, string word)
    {
        int first = name.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        for (int at = first; at >= 0 && at + 1 < name.Length;
             at = name.IndexOf(word, at + 1, StringComparison.OrdinalIgnoreCase))
            if (IsWordStart(name, at))
                return at;
        return first;
    }

    /// <summary>Names here are <c>lower_case_words</c>, with the odd CamelCase, digit and path separator.</summary>
    private static bool IsWordStart(string name, int at)
        => at == 0
           || !char.IsLetterOrDigit(name[at - 1])
           || (char.IsUpper(name[at]) && char.IsLower(name[at - 1]))
           || (char.IsDigit(name[at]) && !char.IsDigit(name[at - 1]));

    /// <summary>
    /// The best way to lay the word's letters over the name in order: letters at word starts and letters next to
    /// each other count for it, gaps count against it. The first letter has to start a word.
    /// </summary>
    private static int Spread(string name, string word, Span<int> positions)
    {
        int n = name.Length, m = word.Length;
        if (m < MinSpreadLength || !IsSubsequence(name, word))
            return None;

        const int bad = int.MinValue / 2;
        // best[j]: best score with the current letter placed on name[j].
        Span<int> previous = stackalloc int[n], best = stackalloc int[n];
        short[]? from = positions.IsEmpty ? null : new short[m * n];
        for (int i = 0; i < m; i++)
        {
            char letter = char.ToLowerInvariant(word[i]);
            int reach = bad, reachAt = -1;          // best previous[k] - gap cost, over k < j - 1
            for (int j = 0; j < n; j++)
            {
                if (j >= 2)
                {
                    reach--;                        // every character of a gap costs one
                    if (previous[j - 2] - 4 > reach) // and opening one costs three more
                    {
                        reach = previous[j - 2] - 4;
                        reachAt = j - 2;
                    }
                }
                best[j] = bad;
                if (char.ToLowerInvariant(name[j]) != letter)
                    continue;
                bool start = IsWordStart(name, j);
                if (i == 0)
                {
                    if (start)
                        best[j] = 20 - j;
                    continue;
                }
                int adjacent = j >= 1 ? previous[j - 1] + 8 : bad;
                int step = adjacent >= reach ? adjacent : reach;
                if (step <= bad / 2)
                    continue;
                best[j] = step + (start ? 12 : 0);
                if (from is not null)
                    from[i * n + j] = (short)(adjacent >= reach ? j - 1 : reachAt);
            }
            best.CopyTo(previous);
        }

        int end = -1;
        for (int j = 0; j < n; j++)
            if (previous[j] > bad / 2 && (end < 0 || previous[j] > previous[end]))
                end = j;
        if (end < 0)
            return None;
        int score = SpreadBase + previous[end] * 8 - n;
        if (from is not null)
            for (int i = m - 1, j = end; i >= 0; i--)
            {
                positions[i] = j;
                j = from[i * n + j];
            }
        return Math.Clamp(score, 1, InsideBase - MaxName * 5 - 1);
    }

    private static bool IsSubsequence(string name, string word)
    {
        int at = 0;
        foreach (char c in name)
            if (char.ToLowerInvariant(c) == char.ToLowerInvariant(word[at]) && ++at == word.Length)
                return true;
        return false;
    }
}
