using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace VortexArena.Engine.Console;

/// <summary>A player the <c>@</c> list offers: the name as the player wrote it, and without its colors.</summary>
public readonly record struct ChatMentionCandidate(string RawName, string CleanName);

/// <summary>One <c>@name</c> in a chat text. <paramref name="Start"/> and <paramref name="End"/> (exclusive) are offsets
/// into the raw text, color codes included; <paramref name="Known"/> is false for an <c>@word</c> that is nobody here.</summary>
public readonly record struct ChatMention(int Start, int End, string Name, bool Known, bool Local);

/// <summary>What a chat line that arrived says about mentions, with its <c>@names</c> colored.</summary>
public readonly record struct ChatMentionLine(string Text, bool MentionsLocal, bool FromLocal)
{
    /// <summary>Somebody else called for the local player: the moment for the chime.</summary>
    public bool Alerts => MentionsLocal && !FromLocal;
}

/// <summary>
/// The rules for referring to a player as <c>@name</c> in chat: finding the <c>@query</c> being typed, ranking who it
/// could be, and finding the mentions in a finished line. Names are compared without their colors and without regard to
/// case. A name written in Quake's own letters or in decorated Unicode is also found under its plain letters.
/// </summary>
public static class ChatMentions
{
    /// <summary>The colors of a mention: somebody else's, and the local player's own.</summary>
    public const string OtherColor = "^x5EF", LocalColor = "^xFC4";

    /// <summary>The <c>@query</c> the caret is in: from an <c>@</c> at the start of the line or after a space up to the
    /// caret. An <c>@</c> inside a word (an e-mail address) is none.</summary>
    public static bool TryGetQuery(string? text, int caret, out int start, out string query)
    {
        start = -1;
        query = "";
        if (string.IsNullOrEmpty(text)) return false;
        caret = Math.Clamp(caret, 0, text.Length);
        int at = caret;
        while (at > 0 && !char.IsWhiteSpace(text[at - 1])) at--;
        if (at >= caret || text[at] != '@') return false;
        start = at;
        query = text[(at + 1)..caret];
        return true;
    }

    /// <summary>The players a query could mean: names that begin with it first, then names that contain it, each in
    /// alphabetical order. An empty query means everybody. <paramref name="exclude"/> (the player who types) is left out.</summary>
    public static List<ChatMentionCandidate> Rank(string? query, IReadOnlyList<string>? players, string? exclude = null)
    {
        var found = new List<(int Rank, ChatMentionCandidate Who)>();
        string q = ChatFormatting.StripColorCodes(query), self = Clean(exclude);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < (players?.Count ?? 0); i++)
        {
            string clean = Clean(players![i]);
            if (clean.Length == 0 || (self.Length > 0 && Same(clean, self)) || !seen.Add(clean)) continue;
            string plain = Plain(clean);
            int rank = Begins(clean, q) || Begins(plain, q) || Begins(TrimSymbols(plain), q) ? 0
                : Contains(clean, q) || Contains(plain, q) ? 1 : -1;
            if (rank >= 0) found.Add((rank, new ChatMentionCandidate(players[i], clean)));
        }
        found.Sort((a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : string.Compare(a.Who.CleanName, b.Who.CleanName, StringComparison.OrdinalIgnoreCase));
        return found.ConvertAll(f => f.Who);
    }

    /// <summary>How a name is typed into a message: without colors, and with a caret of its own kept from starting one.</summary>
    public static string Handle(string? name) => "@" + Clean(name).Replace("^", "^^", StringComparison.Ordinal);

    /// <summary>The mentions in a text. Of the names that fit, the longest is meant ("@Al Pacino" is not "@Al"), and a
    /// name must end where the word ends: "@Al" is not found in "@Alice".</summary>
    public static List<ChatMention> Find(string? text, string? localPlayer, IReadOnlyList<string>? players) =>
        Find(new Visible(text), 0, localPlayer, Names(localPlayer, players));

    /// <summary>Whether a message calls for the local player.</summary>
    public static bool MentionsLocalPlayer(string? message, string? localPlayer, IReadOnlyList<string>? players)
    {
        foreach (ChatMention m in Find(message, localPlayer, players))
            if (m.Local) return true;
        return false;
    }

    /// <summary>Color the mentions of a line that arrived ("Alice: hello @Bob"), and tell whether it calls for the local
    /// player and whether that player wrote it. The sender's own name in front is never a mention.</summary>
    public static ChatMentionLine Read(string? line, string? localPlayer, IReadOnlyList<string>? players)
    {
        if (string.IsNullOrEmpty(line)) return new ChatMentionLine("", false, false);
        if (line.IndexOf('@') < 0) return new ChatMentionLine(line, false, false);
        var visible = new Visible(line);
        List<Known> names = Names(localPlayer, players);
        int body = Body(visible.Text, names, Clean(localPlayer), out bool own);
        List<ChatMention> found = Find(visible, body, localPlayer, names);
        return new ChatMentionLine(Color(line, found), found.Exists(m => m.Local), own);
    }

    /// <summary>The text with each mention in its color, and the color it interrupted taken up again behind it.</summary>
    public static string Color(string text, IReadOnlyList<ChatMention> mentions)
    {
        if (mentions.Count == 0) return text;
        var sb = new StringBuilder(text.Length + mentions.Count * 10);
        string active = "^7";
        int next = 0;
        for (int i = 0; i < text.Length;)
        {
            bool inside = next < mentions.Count && i >= mentions[next].Start;
            if (inside && i == mentions[next].Start) sb.Append(mentions[next].Local ? LocalColor : OtherColor);
            int length = 1;
            if (text[i] == '^' && ChatFormatting.TryConsumeColorTag(text, i, out length, out bool escaped))
            {
                string tag = text.Substring(i, length);
                if (!escaped && tag != "^BOLD") active = tag;
                if (escaped || !inside) sb.Append(tag);       // a mention is all one color
            }
            else
            {
                length = 1;
                sb.Append(text[i]);
            }
            i += length;
            if (inside && i >= mentions[next].End) { sb.Append(active); next++; }
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------------------------------------- names

    /// <summary>A name to look for, in one of its spellings.</summary>
    private readonly record struct Known(string Spelling, string Name);

    // Longest first, so the first that fits is the one that is meant.
    private static List<Known> Names(string? localPlayer, IReadOnlyList<string>? players)
    {
        var l = new List<Known>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? raw)
        {
            string clean = Clean(raw);
            if (clean.Length > 0 && seen.Add(clean)) l.Add(new Known(clean, clean));
        }
        Add(localPlayer);
        for (int i = 0; i < (players?.Count ?? 0); i++) Add(players![i]);
        for (int i = 0, exact = l.Count; i < exact; i++)      // the plain spelling, unless somebody is really called that
        {
            string plain = TrimSymbols(Plain(l[i].Name));
            if (plain.Length > 0 && seen.Add(plain)) l.Add(new Known(plain, l[i].Name));
        }
        l.Sort((a, b) => b.Spelling.Length.CompareTo(a.Spelling.Length));
        return l;
    }

    private static string Clean(string? name) => ChatFormatting.StripColorCodes(name).Trim();
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool Begins(string s, string with) => s.StartsWith(with, StringComparison.OrdinalIgnoreCase);
    private static bool Contains(string s, string part) => s.Contains(part, StringComparison.OrdinalIgnoreCase);
    private static bool At(string s, int at, string part) => string.Compare(s, at, part, 0, part.Length, StringComparison.OrdinalIgnoreCase) == 0 && at + part.Length <= s.Length;

    /// <summary>A name in plain letters: Quake's character set (U+E000 to U+E0FF: a second alphabet, golden digits and
    /// pictures) and decorated or accented Unicode letters become what they stand for; pictures are dropped.</summary>
    public static string Plain(string? name)
    {
        string s = name ?? "";
        bool ascii = true;
        foreach (char c in s) if (c >= 0x80) { ascii = false; break; }
        if (ascii) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (i + 1 < s.Length && char.IsSurrogatePair(s[i], s[i + 1]))
            {
                int letter = char.ConvertToUtf32(s[i], s[i + 1]);
                if (letter is >= 0x1D400 and <= 0x1D6A3) sb.Append(Letter((letter - 0x1D400) % 52));      // mathematical styles
                else if (letter is >= 0x1D7CE and <= 0x1D7FF) sb.Append((char)('0' + (letter - 0x1D7CE) % 10));
                else if (letter is >= 0x1F130 and <= 0x1F149) sb.Append((char)('A' + letter - 0x1F130)); // in a square
                else sb.Append(s, i, 2);
                i++;
                continue;
            }
            char c = Glyph(s[i]);
            if (c == '\0' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c switch
            {
                >= '\u00C0' and <= '\u017F' => Latin[c - 0xC0],
                >= '\u24B6' and <= '\u24E9' => Letter(c - 0x24B6),                                       // in a circle
                >= '\uFF01' and <= '\uFF5E' => (char)(c - 0xFEE0),                                       // full width
                _ => c,
            });
        }
        return sb.ToString();
    }

    private static char Letter(int i) => (char)(i < 26 ? 'A' + i : 'a' + i - 26);

    // U+00C0 to U+017F without their accents. By hand: the game runs without the Unicode tables of the system
    // (InvariantGlobalization), where string.Normalize changes nothing.
    private const string Latin =
        "AAAAAAACEEEEIIIIDNOOOOOxOUUUUYPsaaaaaaaceeeeiiiidnooooo/ouuuuypy" +
        "AaAaAaCcCcCcCcDdDdEeEeEeEeEeGgGgGgGgHhHhIiIiIiIiIiIiJjKkkLlLlLlLlLl" +
        "NnNnNnnNnOoOoOoOoRrRrRrSsSsSsSsTtTtTtUuUuUuUuUuUuWwYyYZzZzZzs";

    // '\0' for one of the pictures.
    private static char Glyph(char c)
    {
        if (c is < '\uE000' or > '\uE0FF') return c;
        int b = c & 0x7F;
        return b is >= 0x20 and < 0x7F ? (char)b : b is >= 0x12 and <= 0x1B ? (char)('0' + b - 0x12) : b == 0x10 ? '[' : b == 0x11 ? ']' : '\0';
    }

    private static string TrimSymbols(string s)
    {
        int a = 0, b = s.Length;
        while (a < b && !Wordy(s, a) && !char.IsSurrogate(s[a])) a++;
        while (b > a && !Wordy(s, b - 1) && !char.IsSurrogate(s[b - 1])) b--;
        return s[a..b];
    }

    /// <summary>The character at an offset is part of a word.</summary>
    private static bool Wordy(string s, int i) => s[i] == '_' || (Glyph(s[i]) is var g && g != s[i] ? char.IsLetterOrDigit(g) : char.IsLetterOrDigit(s, i));

    // ---------------------------------------------------------------------------------------------- messages

    /// <summary>A text as it is seen, without its color codes, and where each character of it is in the raw text.</summary>
    private sealed class Visible
    {
        public readonly string Text;
        public readonly List<int> From = new(), To = new();

        public Visible(string? raw)
        {
            raw ??= "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length;)
            {
                int length = 1;
                char c = raw[i];
                if (c == '^' && ChatFormatting.TryConsumeColorTag(raw, i, out length, out bool escaped))
                {
                    if (!escaped) { i += length; continue; }
                }
                else length = 1;
                sb.Append(c);
                From.Add(i);
                To.Add(i + length);
                i += length;
            }
            Text = sb.ToString();
        }
    }

    private static List<ChatMention> Find(Visible visible, int from, string? localPlayer, List<Known> names)
    {
        var found = new List<ChatMention>();
        string text = visible.Text, local = Clean(localPlayer);
        for (int i = from; i < text.Length; i++)
        {
            if (text[i] != '@' || (i > 0 && Wordy(text, i - 1))) continue;
            int end = 0;
            string name = "";
            foreach (Known k in names)
            {
                int stop = i + 1 + k.Spelling.Length;
                if (!At(text, i + 1, k.Spelling) || (stop < text.Length && Wordy(text, stop))) continue;
                (end, name) = (stop, k.Name);
                break;
            }
            bool known = end > 0;
            if (!known)
            {
                end = Token(text, i + 1);
                if (end <= i + 1) continue;
                string word = text[(i + 1)..end];
                name = word;
                // "@Al" for "Al Pacino", when nobody else's name begins with that word.
                if (FirstWordOf(word, names) is { } whole) (known, name) = (true, whole);
            }
            found.Add(new ChatMention(visible.From[i], visible.To[end - 1], name, known, known && local.Length > 0 && Same(name, local)));
            i = end - 1;
        }
        return found;
    }

    // Where the word after an @ ends: at a space, without the punctuation of the sentence around it.
    private static int Token(string text, int from)
    {
        int end = from;
        while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] != '@') end++;
        while (end > from && !Wordy(text, end - 1) && !char.IsSurrogate(text[end - 1])) end--;
        return end;
    }

    private static string? FirstWordOf(string word, List<Known> names)
    {
        if (word.Length < 2) return null;
        string? found = null;
        foreach (Known k in names)
        {
            if (k.Spelling.Length <= word.Length || !Begins(k.Spelling, word) || !char.IsWhiteSpace(k.Spelling[word.Length])) continue;
            if (found is not null && !Same(found, k.Name)) return null;
            found = k.Name;
        }
        return found;
    }

    /// <summary>Where the message begins behind its sender, in the forms servers write: "Alice: hello", "(Alice) hello"
    /// for the team, "* Alice waves", "* Alice tells you: hello", "* You tell Alice: hello".</summary>
    private static int Body(string text, List<Known> names, string local, out bool own)
    {
        own = false;
        int at = 0;
        while (at < text.Length && text[at] < ' ') at++;      // the marks of a chat line
        bool star = At(text, at, "* ");
        if (star) at += 2;
        else if (at < text.Length && text[at] == '(') at++;
        if (star && At(text, at, "You tell "))
        {
            own = true;
            int colon = text.IndexOf(": ", at, StringComparison.Ordinal);
            return colon < 0 ? at : colon + 2;
        }
        foreach (Known k in names)
        {
            int end = at + k.Spelling.Length;
            if (!Same(k.Spelling, k.Name) || !At(text, at, k.Spelling) || (end < text.Length && Wordy(text, end))) continue;
            own = local.Length > 0 && Same(k.Name, local);
            return end;
        }
        return 0;
    }
}

/// <summary>
/// The list of players that opens over the chat line while an <c>@query</c> is typed: who is in it, which one is picked
/// and which part is shown. It closes by itself when the caret leaves the query, and stays closed for that <c>@</c> once
/// the player has dismissed it.
/// </summary>
public sealed class ChatMentionPicker
{
    public const int Rows = 6;

    private static readonly List<ChatMentionCandidate> None = new();
    private int _start = -1, _dismissed = -1;
    private string _query = "";

    public IReadOnlyList<ChatMentionCandidate> Candidates { get; private set; } = None;
    public int Selected { get; private set; }
    /// <summary>The first row shown; at most <see cref="Rows"/> are.</summary>
    public int First { get; private set; }
    public bool IsOpen => Candidates.Count > 0;

    /// <summary>What was typed is already the picked name in full: there is nothing left to accept, so Enter sends.</summary>
    public bool IsComplete => IsOpen && string.Equals("@" + _query, ChatMentions.Handle(Candidates[Selected].RawName), StringComparison.OrdinalIgnoreCase);

    /// <summary>The text, the caret or the players changed.</summary>
    public void Update(string? text, int caret, IReadOnlyList<string>? players, string? exclude = null)
    {
        if (!ChatMentions.TryGetQuery(text, caret, out int start, out string query)) { Reset(); return; }
        if (start == _dismissed) { Candidates = None; return; }
        _dismissed = -1;
        string? kept = IsOpen && start == _start && query == _query ? Candidates[Selected].CleanName : null;
        (_start, _query) = (start, query);
        List<ChatMentionCandidate> found = ChatMentions.Rank(query, players, exclude);
        Candidates = found;
        Selected = kept is null ? 0 : Math.Max(0, found.FindIndex(c => c.CleanName == kept));
        if (kept is null) First = 0;
        Follow();
    }

    /// <summary>The next or the previous player, around the ends.</summary>
    public void Move(int by)
    {
        if (!IsOpen) return;
        Selected = ((Selected + by) % Candidates.Count + Candidates.Count) % Candidates.Count;
        Follow();
    }

    /// <summary>Close the list for this <c>@</c>; what was typed stays.</summary>
    public void Dismiss()
    {
        if (IsOpen) _dismissed = _start;
        Candidates = None;
    }

    public void Reset()
    {
        Candidates = None;
        Selected = First = 0;
        _start = _dismissed = -1;
        _query = "";
    }

    private void Follow() => First = Math.Clamp(Math.Clamp(First, Selected - Rows + 1, Selected), 0, Math.Max(0, Candidates.Count - Rows));
}
