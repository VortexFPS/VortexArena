using System;
using System.Collections.Generic;
using VortexArena.Common.Diagnostics;

namespace VortexArena.Engine.Console;

/// <summary>One line of the console, kept as it was rendered when it arrived.</summary>
/// <param name="Id">Counts up from 1 and is never reused.</param>
/// <param name="TimeUtc">When it was logged.</param>
/// <param name="Text">The rendered text, with its <c>^</c> colour codes. May span several lines.</param>
/// <param name="Plain">The same without colour codes, which is what a search looks at.</param>
/// <param name="IsReply">Printed while a line typed into the console was running.</param>
public sealed record ConsoleLine(
    long Id, DateTime TimeUtc, ConsoleChannel Channel, LogLevel Level, string Text, string Plain, bool IsReply);

/// <summary>
/// Which console lines are shown: one channel or all of them, and optionally only lines holding every word of a
/// search. Replies to commands typed after the filter was set are always shown: otherwise typing <c>cvarlist</c>
/// with only Chat showing would look like a console that does nothing.
/// </summary>
public sealed class ConsoleFilter
{
    private string[] _words = Array.Empty<string>();

    /// <summary>The one channel shown, or null for all.</summary>
    public ConsoleChannel? Channel { get; private set; }

    public string Query { get; private set; } = "";

    /// <summary>The words of <see cref="Query"/>.</summary>
    public IReadOnlyList<string> Words => _words;

    /// <summary>Replies with a higher id than this are shown whatever the filter says.</summary>
    public long RepliesAfter { get; private set; }

    /// <summary>True when some lines may be hidden.</summary>
    public bool IsActive => Channel is not null || _words.Length > 0;

    /// <summary>Change the filter. False when it already was this. <paramref name="lastId"/> is the newest line's id.</summary>
    public bool Set(ConsoleChannel? channel, string? query, long lastId)
    {
        query = (query ?? "").Trim();
        if (channel == Channel && query == Query)
            return false;
        Channel = channel;
        Query = query;
        _words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        RepliesAfter = lastId;
        return true;
    }

    public bool Shows(ConsoleLine line)
    {
        if (line.IsReply && line.Id > RepliesAfter)
            return true;
        if (Channel is { } channel && line.Channel != channel)
            return false;
        foreach (string word in _words)
            if (!line.Plain.Contains(word, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }
}

/// <summary>
/// Every line the console holds, whatever the filter shows, so that switching back to All brings back what a
/// filter hid. Also counts, per channel, the lines the player has not had in front of them.
/// </summary>
public sealed class ConsoleLineStore
{
    private readonly Queue<ConsoleLine> _lines = new();
    private readonly int _capacity;
    private readonly int[] _unread = new int[ConsoleChannels.Count];

    public ConsoleLineStore(int capacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public int Count => _lines.Count;

    /// <summary>The id of the newest line ever added; clearing does not reset it.</summary>
    public long LastId { get; private set; }

    /// <summary>
    /// Keep a line. <paramref name="seen"/>: the player has it in front of them. An error counts as unread even
    /// then, until Errors itself is opened: in a busy log it is easily missed.
    /// </summary>
    public ConsoleLine Add(DateTime timeUtc, ConsoleChannel channel, LogLevel level, string text, bool isReply, bool seen)
    {
        var line = new ConsoleLine(++LastId, timeUtc, channel, level, text, Log.StripColors(text), isReply);
        _lines.Enqueue(line);
        while (_lines.Count > _capacity)
            _lines.Dequeue();
        if (!seen || channel == ConsoleChannel.Errors)
            _unread[(int)channel]++;
        return line;
    }

    public int Unread(ConsoleChannel channel) => _unread[(int)channel];

    /// <summary>The player opened <paramref name="channel"/>, or all of them (null). All leaves the error count,
    /// which only opening Errors clears.</summary>
    public void MarkSeen(ConsoleChannel? channel)
    {
        if (channel is { } one)
        {
            _unread[(int)one] = 0;
            return;
        }
        for (int i = 0; i < _unread.Length; i++)
            if (i != (int)ConsoleChannel.Errors)
                _unread[i] = 0;
    }

    /// <summary>Forget every line and every count.</summary>
    public void Clear()
    {
        _lines.Clear();
        Array.Clear(_unread);
    }

    /// <summary>
    /// Replace every line: <paramref name="fill"/> adds them again, rendered differently.
    /// <paramref name="keepUnread"/>: the counts stay what they were, since nothing new arrived.
    /// </summary>
    public void Reload(bool keepUnread, Action fill)
    {
        int[] unread = (int[])_unread.Clone();
        Clear();
        fill();
        if (keepUnread)
            unread.CopyTo(_unread, 0);
    }

    /// <summary>The newest <paramref name="max"/> lines the filter shows, oldest first.</summary>
    public List<ConsoleLine> Select(ConsoleFilter filter, int max)
    {
        var shown = new List<ConsoleLine>();
        foreach (ConsoleLine line in _lines)
            if (filter.Shows(line))
                shown.Add(line);
        if (shown.Count > max)
            shown.RemoveRange(0, shown.Count - max);
        return shown;
    }
}

/// <summary>
/// Which stored line each paragraph of the text widget came from. It lets a view that is frozen on some line be
/// frozen on the same line again after the filter, the timestamps or the log level rebuilt the text.
/// </summary>
public sealed class ConsoleParagraphMap
{
    private readonly List<long> _ids = new();

    public int Count => _ids.Count;

    public void Append(long id, int paragraphs)
    {
        for (int i = 0; i < paragraphs; i++)
            _ids.Add(id);
    }

    /// <summary>The oldest <paramref name="paragraphs"/> were dropped from the widget.</summary>
    public void TrimStart(int paragraphs) => _ids.RemoveRange(0, Math.Clamp(paragraphs, 0, _ids.Count));

    public void Clear() => _ids.Clear();

    /// <summary>The line at <paramref name="paragraph"/>; 0 when the widget is empty.</summary>
    public long IdAt(int paragraph) => _ids.Count == 0 ? 0 : _ids[Math.Clamp(paragraph, 0, _ids.Count - 1)];

    /// <summary>The first paragraph belonging to line <paramref name="id"/> or a later one; the last paragraph when
    /// every line is older.</summary>
    public int ParagraphFor(long id) => Math.Max(0, Math.Min(FirstAtLeast(id), _ids.Count - 1));

    /// <summary>How many paragraphs belong to lines after <paramref name="id"/>.</summary>
    public int CountAfter(long id) => _ids.Count - FirstAtLeast(id + 1);

    private int FirstAtLeast(long id)
    {
        int low = 0, high = _ids.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (_ids[mid] < id)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }
}
