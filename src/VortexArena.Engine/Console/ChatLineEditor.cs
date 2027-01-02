using System;
using System.Collections.Generic;

namespace VortexArena.Engine.Console;

/// <summary>
/// Godot-free DarkPlaces-faithful chat input line editor (<c>Key_Message</c> / <c>Key_Parse_CommonKeys</c>):
/// movable caret, Left/Right word-jump, Home/End, Backspace/Delete, Ctrl+Backspace/Ctrl+W word erase, Ctrl+U
/// clear-to-start, Ctrl+K clear-to-end, Up/Down message history with draft preservation, and Tab player-name
/// completion with cycling.
/// </summary>
public sealed class ChatLineEditor
{
    public const int DefaultMaxLength = 255;
    public const int MaxHistoryEntries = 32;

    private readonly List<string> _history = new();
    private string _text = "";
    private int _caret;
    private int _historyPos = -1; // -1 = editing live draft; 0..Count-1 = browsing _history
    private string _draft = "";

    // Active Tab-completion cycle state (cleared on any non-Tab edit/move).
    private int _tabTokenStart = -1;
    private string _tabPrefix = "";
    private readonly List<string> _tabMatches = new();
    private int _tabIndex = -1;
    private bool _tabMention;   // the cycle is through @names

    public int MaxLength { get; }

    public string Text => _text;
    public int Caret => _caret;
    public IReadOnlyList<string> History => _history;

    public ChatLineEditor(int maxLength = DefaultMaxLength)
    {
        MaxLength = Math.Max(1, maxLength);
    }

    /// <summary>
    /// Format a <c>commandmode</c> prefill (DP <c>console.c</c> <c>Con_MsgCmdMode</c>:
    /// <c>dpsnprintf(chat_buffer, sizeof(chat_buffer), "%s ", Cmd_Args(cmd))</c>): preserves quotes and internal
    /// spacing and ensures a trailing space when non-empty so the player can immediately type the message.
    /// </summary>
    public static string FormatCommandModePrefill(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
            return "";
        string trimmed = rawArgs.TrimStart();
        return trimmed.EndsWith(' ') ? trimmed : trimmed + " ";
    }

    /// <summary>Reset line buffer to <paramref name="prefill"/> with caret at the end (history is preserved).</summary>
    public void Reset(string? prefill = null)
    {
        _text = prefill ?? "";
        if (_text.Length > MaxLength)
            _text = _text[..MaxLength];
        _caret = _text.Length;
        _historyPos = -1;
        _draft = "";
        ResetTabState();
    }

    /// <summary>Insert text at the caret (stripping CR and collapsing LF to space), respecting <see cref="MaxLength"/>.</summary>
    public bool Insert(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return false;
        string cleaned = raw.Replace("\r", "").Replace("\n", " ");
        int room = MaxLength - _text.Length;
        if (room <= 0)
            return false;
        if (cleaned.Length > room)
            cleaned = cleaned[..room];
        if (cleaned.Length == 0)
            return false;

        _text = _text.Insert(_caret, cleaned);
        _caret += cleaned.Length;
        _historyPos = -1;
        ResetTabState();
        return true;
    }

    public bool Backspace()
    {
        ResetTabState();
        if (_caret <= 0)
            return false;
        _text = _text.Remove(_caret - 1, 1);
        _caret--;
        _historyPos = -1;
        return true;
    }

    public bool Delete()
    {
        ResetTabState();
        if (_caret >= _text.Length)
            return false;
        _text = _text.Remove(_caret, 1);
        _historyPos = -1;
        return true;
    }

    /// <summary>Ctrl+Backspace / Ctrl+W: erase the word (and trailing spaces) immediately before the caret.</summary>
    public bool DeleteWordBack()
    {
        ResetTabState();
        if (_caret <= 0)
            return false;
        int start = PrevWordStart(_text, _caret);
        _text = _text.Remove(start, _caret - start);
        _caret = start;
        _historyPos = -1;
        return true;
    }

    /// <summary>Ctrl+U: erase everything before the caret.</summary>
    public bool ClearToStart()
    {
        ResetTabState();
        if (_caret <= 0)
            return false;
        _text = _text[_caret..];
        _caret = 0;
        _historyPos = -1;
        return true;
    }

    /// <summary>Ctrl+K: erase everything from the caret to the end.</summary>
    public bool ClearToEnd()
    {
        ResetTabState();
        if (_caret >= _text.Length)
            return false;
        _text = _text[.._caret];
        _historyPos = -1;
        return true;
    }

    public void MoveLeft(bool byWord = false)
    {
        ResetTabState();
        if (_caret <= 0) return;
        _caret = byWord ? PrevWordStart(_text, _caret) : _caret - 1;
    }

    public void MoveRight(bool byWord = false)
    {
        ResetTabState();
        if (_caret >= _text.Length) return;
        _caret = byWord ? NextWordEnd(_text, _caret) : _caret + 1;
    }

    public void Home()
    {
        ResetTabState();
        _caret = 0;
    }

    public void End()
    {
        ResetTabState();
        _caret = _text.Length;
    }

    /// <summary>Up arrow: step backward into previously sent chat messages, preserving any unsent draft.</summary>
    public bool HistoryPrev()
    {
        ResetTabState();
        if (_history.Count == 0)
            return false;
        if (_historyPos < 0)
        {
            _draft = _text;
            _historyPos = _history.Count - 1;
        }
        else if (_historyPos > 0)
        {
            _historyPos--;
        }
        else
        {
            return false;
        }

        _text = _history[_historyPos];
        _caret = _text.Length;
        return true;
    }

    /// <summary>Down arrow: step forward through message history, returning to the live draft at the bottom.</summary>
    public bool HistoryNext()
    {
        ResetTabState();
        if (_historyPos < 0)
            return false;

        if (_historyPos < _history.Count - 1)
        {
            _historyPos++;
            _text = _history[_historyPos];
        }
        else
        {
            _historyPos = -1;
            _text = _draft;
        }
        _caret = _text.Length;
        return true;
    }

    /// <summary>Record a submitted message in history (deduplicating consecutive repeats).</summary>
    public void CommitHistory(string? submitted)
    {
        string trimmed = (submitted ?? "").Trim();
        if (trimmed.Length == 0)
            return;
        if (_history.Count > 0 && string.Equals(_history[^1], trimmed, StringComparison.Ordinal))
            return;
        _history.Add(trimmed);
        if (_history.Count > MaxHistoryEntries)
            _history.RemoveAt(0);
    }

    /// <summary>
    /// Tab-complete the word immediately before the caret against live player names (matched decolorized,
    /// case-insensitively). Repeated Tab presses cycle through all matching players. Appends <c>": "</c> when
    /// completing at the start of the line, or <c>" "</c> mid-line.
    /// </summary>
    public bool TabComplete(IReadOnlyList<string>? playerNames)
    {
        if (playerNames is null || playerNames.Count == 0)
            return false;

        // Continuing an active Tab cycle: replace previous completion with next match.
        if (_tabIndex >= 0 && _tabMatches.Count > 0 && _tabTokenStart >= 0 && _tabTokenStart <= _caret)
        {
            _tabIndex = (_tabIndex + 1) % _tabMatches.Count;
            ApplyTabReplacement(_tabMatches[_tabIndex]);
            return true;
        }

        // Find the token immediately preceding the caret.
        int tokenStart = _caret;
        while (tokenStart > 0 && !char.IsWhiteSpace(_text[tokenStart - 1]))
            tokenStart--;

        string prefix = _text.Substring(tokenStart, _caret - tokenStart);
        if (prefix.Length == 0)
            return false;

        string cleanPrefix = ChatFormatting.StripColorCodes(prefix);
        if (cleanPrefix.Length == 0)
            return false;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _tabMatches.Clear();
        for (int i = 0; i < playerNames.Count; i++)
        {
            string rawName = playerNames[i];
            if (string.IsNullOrWhiteSpace(rawName))
                continue;
            string cleanName = ChatFormatting.StripColorCodes(rawName).Trim();
            if (cleanName.Length == 0)
                continue;
            if (cleanName.StartsWith(cleanPrefix, StringComparison.OrdinalIgnoreCase) && seen.Add(cleanName))
                _tabMatches.Add(cleanName);
        }

        if (_tabMatches.Count == 0)
            return false;

        _tabMatches.Sort(StringComparer.OrdinalIgnoreCase);
        _tabTokenStart = tokenStart;
        _tabPrefix = prefix;
        _tabIndex = 0;
        ApplyTabReplacement(_tabMatches[0]);
        return true;
    }

    /// <summary>
    /// Replace the <c>@query</c> at the caret by the picked player's <c>@name</c> and a space, with the caret behind it.
    /// The whole word goes, also when the caret stands inside it, and a space that already follows is not doubled. Tab
    /// right afterwards goes on to the next candidate. False, and nothing changed, without a query or when the name
    /// does not fit into the line.
    /// </summary>
    public bool SelectMentionCandidate(IReadOnlyList<ChatMentionCandidate>? candidates, int index)
    {
        if (candidates is null || (uint)index >= (uint)candidates.Count
            || !ChatMentions.TryGetQuery(_text, _caret, out int start, out _))
            return false;
        int end = _caret;
        while (end < _text.Length && !char.IsWhiteSpace(_text[end])) end++;
        if (end < _text.Length && _text[end] == ' ') end++;
        string handle = ChatMentions.Handle(candidates[index].RawName);
        if (_text.Length - (end - start) + handle.Length > MaxLength)
            return false;

        ResetTabState();
        for (int i = 0; i < candidates.Count; i++)
            _tabMatches.Add(ChatMentions.Handle(candidates[i].RawName));
        _tabTokenStart = start;
        _tabIndex = index;
        _tabMention = true;
        _caret = end;
        ApplyTabReplacement(handle);
        return true;
    }

    private void ApplyTabReplacement(string match)
    {
        string suffix = _tabTokenStart == 0 && !_tabMention ? ": " : " ";
        string replacement = match + suffix;
        int replaceLen = _caret - _tabTokenStart;
        int newTotal = _text.Length - replaceLen + replacement.Length;
        if (newTotal > MaxLength)
        {
            int allowed = Math.Max(0, MaxLength - (_text.Length - replaceLen));
            replacement = replacement[..allowed];
        }

        _text = _text.Remove(_tabTokenStart, replaceLen).Insert(_tabTokenStart, replacement);
        _caret = _tabTokenStart + replacement.Length;
        _historyPos = -1;
    }

    private void ResetTabState()
    {
        _tabTokenStart = -1;
        _tabPrefix = "";
        _tabMatches.Clear();
        _tabIndex = -1;
        _tabMention = false;
    }

    private static int PrevWordStart(string s, int caret)
    {
        int i = Math.Clamp(caret, 0, s.Length);
        while (i > 0 && char.IsWhiteSpace(s[i - 1])) i--;
        while (i > 0 && !char.IsWhiteSpace(s[i - 1])) i--;
        return i;
    }

    private static int NextWordEnd(string s, int caret)
    {
        int i = Math.Clamp(caret, 0, s.Length);
        while (i < s.Length && !char.IsWhiteSpace(s[i])) i++;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }
}
