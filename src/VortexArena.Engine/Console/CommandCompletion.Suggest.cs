using System;
using System.Collections.Generic;
using System.Linq;

namespace VortexArena.Engine.Console;

/// <summary>What kind of thing a suggestion is; the drawer's chip says it.</summary>
public enum CompletionKind { Cvar, Command, Alias, Map, Mode, Value, Key, File, Nick }

/// <summary>One line of the completion drawer.</summary>
/// <param name="Text">What it puts in the line, and what is shown.</param>
/// <param name="Positions">Which characters of <paramref name="Text"/> the typed word matched.</param>
/// <param name="Value">A cvar's value as it may be shown ("(private)" when it may not), else "".</param>
/// <param name="Default">A cvar's default, else "".</param>
/// <param name="Modified">The value is not the default.</param>
/// <param name="Flags">A cvar's state in words: changed, saved, read-only.</param>
/// <param name="Description">The help text.</param>
public sealed record CompletionItem(CompletionKind Kind, string Text, int[] Positions,
    string Value = "", string Default = "", bool Modified = false, string Flags = "", string Description = "")
{
    /// <summary>The chip's caption.</summary>
    public string Chip => Kind switch
    {
        CompletionKind.Cvar => "cvar",
        CompletionKind.Command => "cmd",
        CompletionKind.Alias => "alias",
        CompletionKind.Map => "map",
        CompletionKind.Mode => "mode",
        CompletionKind.Value => "value",
        CompletionKind.Key => "key",
        CompletionKind.File => "file",
        _ => "nick",
    };
}

/// <summary>The suggestions for the word at the caret.</summary>
/// <param name="Items">Best first, at most as many as asked for.</param>
/// <param name="Total">How many matched altogether.</param>
/// <param name="Start">Where the word starts in the line.</param>
/// <param name="End">Where it ends: the caret.</param>
public sealed record CompletionSuggestions(IReadOnlyList<CompletionItem> Items, int Total, int Start, int End)
{
    public static readonly CompletionSuggestions None = new(Array.Empty<CompletionItem>(), 0, 0, 0);
}

public sealed partial class CommandCompletion
{
    /// <summary>
    /// Rank everything the word at the caret could become (<see cref="FuzzyMatch"/>). Prints nothing and leaves
    /// Tab's own state alone.
    /// </summary>
    /// <param name="all">Also answer where a list would be in the way while typing: an empty line, and arguments
    /// nothing is known about (<c>say cl_bob</c>). Set when the player asked with Tab.</param>
    public CompletionSuggestions Suggest(string line, int caret, int max, bool all = false)
    {
        line ??= "";
        caret = Math.Clamp(caret, 0, line.Length);
        int start = caret;
        while (start > 0 && Array.IndexOf(Delimiters, line[start - 1]) < 0)
            start--;
        string token = line[start..caret], head = line[..start];

        int segment = SegmentStart(line, caret);
        int space = line.IndexOf(' ', segment);
        ArgumentRule? rule = null;
        if (space >= 0 && start > space)
        {
            string command = line[segment..space];
            rule = start == space + 1
                ? FirstArgument(command, head)
                : SecondArgument(command, line[(space + 1)..start].Trim(), head);
            if (rule is null && !all)
                return CompletionSuggestions.None;
        }
        else if (token.Length == 0 && !all)
        {
            return CompletionSuggestions.None;
        }

        var found = new List<(int Score, CompletionKind Kind, string Name)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Consider(CompletionKind kind, IEnumerable<string> names, bool ranked = true)
        {
            foreach (string name in names)
            {
                int score = FuzzyMatch.Score(name, token);
                if (score != FuzzyMatch.None && seen.Add(name))
                    // Values keep the order the help text lists them in.
                    found.Add((ranked ? score : -found.Count, kind, name));
            }
        }

        if (rule is not null)
        {
            Consider(rule.Kind, rule.Patterns is { } patterns ? Files(patterns, token) : rule.Names, rule.Sort);
        }
        else
        {
            Consider(CompletionKind.Command, _interp.CommandNames.Concat(_builtins));
            Consider(CompletionKind.Cvar, _cvars.Names);
            Consider(CompletionKind.Alias, _interp.Aliases.Keys);
            if (token.Length > 0 && NickNames is not null)
                Consider(CompletionKind.Nick, NickNames().Select(StripColors).Where(n => n.Length > 0));
        }

        found.Sort((a, b) => a.Score != b.Score
            ? b.Score.CompareTo(a.Score)
            : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        List<CompletionItem> items = found.Take(max).Select(f => Describe(f.Kind, f.Name, token, rule)).ToList();
        return new CompletionSuggestions(items, found.Count, start, caret);
    }

    private IEnumerable<string> Files(string patterns, string token)
    {
        string directory = token[..(token.LastIndexOf('/') + 1)];
        foreach (string pattern in patterns.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            foreach (string path in FileSearch!(pattern.Contains('/') ? pattern : directory + pattern))
                yield return path;
    }

    private CompletionItem Describe(CompletionKind kind, string name, string token, ArgumentRule? rule)
    {
        int[] positions = FuzzyMatch.Positions(name, token);
        switch (kind)
        {
            case CompletionKind.Cvar:
                return new CompletionItem(kind, name, positions,
                    CvarFormatter.Shown(_cvars, name, _cvars.GetString(name)),
                    CvarFormatter.Shown(_cvars, name, _cvars.GetDefault(name)),
                    _cvars.IsModified(name), CvarFormatter.Flags(_cvars, name), StripColors(_cvars.GetDescription(name)));
            case CompletionKind.Command:
                string help = _interp.CommandDescription(name);
                return new CompletionItem(kind, name, positions,
                    Description: StripColors(help.Length > 0 ? help : _builtinHelp(name)));
            case CompletionKind.Alias:
                return new CompletionItem(kind, name, positions,
                    Description: _interp.Aliases.TryGetValue(name, out string? body)
                        ? "runs: " + Ellipsis(ConsoleRedaction.Redact(body, _cvars.IsPrivate), 200) : "");
            default:
                return new CompletionItem(kind, name, positions, Description: rule?.Meaning?.Invoke(name) ?? "");
        }
    }
}

/// <summary>
/// The completion drawer's state: what it lists, which line is highlighted, and what each key does to the input
/// line. The overlay draws it and applies the lines it returns.
///
/// <para>It opens while typing or on Tab. It never takes a key that would run a command the player typed out in
/// full: Enter only picks a suggestion after the highlight was moved with the arrows.</para>
/// </summary>
public sealed class CompletionDrawer
{
    /// <summary>How many suggestions are fetched; the rest are only counted.</summary>
    public const int MaxItems = 200;

    private readonly CommandCompletion _completion;

    // Where the word started when Escape closed the drawer: it stays closed for that word.
    private int _dismissedStart = -1;

    // The line as it was before Tab started putting suggestions into it.
    private string _line = "";
    private bool _previewing;

    public CompletionDrawer(CommandCompletion completion)
        => _completion = completion ?? throw new ArgumentNullException(nameof(completion));

    public CompletionSuggestions Suggestions { get; private set; } = CompletionSuggestions.None;

    public bool IsOpen => Suggestions.Items.Count > 0;

    /// <summary>The highlighted line.</summary>
    public int Selected { get; private set; }

    /// <summary>True once the arrows moved the highlight, so Enter picks instead of running the line.</summary>
    public bool Navigated { get; private set; }

    public CompletionItem? Current => IsOpen ? Suggestions.Items[Selected] : null;

    /// <summary>Goes up whenever anything drawn changed.</summary>
    public int Revision { get; private set; }

    /// <summary>The player edited the line.</summary>
    public void OnTyped(string line, int caret)
    {
        CompletionSuggestions found = _completion.Suggest(line, caret, MaxItems);
        if (string.IsNullOrWhiteSpace(line) || found.Start != _dismissedStart)
            _dismissedStart = -1;
        Show(_dismissedStart >= 0 ? CompletionSuggestions.None : found, line);
    }

    /// <summary>Close without remembering anything: the line was replaced, or run.</summary>
    public void Close()
    {
        _dismissedStart = -1;
        if (IsOpen)
            Show(CompletionSuggestions.None, "");
    }

    /// <summary>Escape: close, and stay closed until another word is begun. False when it was not open.</summary>
    public bool Dismiss()
    {
        if (!IsOpen)
            return false;
        int start = Suggestions.Start;
        Show(CompletionSuggestions.None, "");
        _dismissedStart = start;
        return true;
    }

    /// <summary>The arrows: move the highlight, wrapping. False when closed, so they walk the history instead.</summary>
    public bool Move(int step)
    {
        if (!IsOpen)
            return false;
        int count = Suggestions.Items.Count;
        // The first Down goes to the second line: the first is already highlighted.
        Selected = ((Selected + step) % count + count) % count;
        Navigated = true;
        Revision++;
        return true;
    }

    /// <summary>Scroll the highlight without wrapping (the mouse wheel).</summary>
    public void Scroll(int step)
    {
        if (!IsOpen)
            return;
        Selected = Math.Clamp(Selected + step, 0, Suggestions.Items.Count - 1);
        Navigated = true;
        Revision++;
    }

    /// <summary>
    /// Tab or Shift+Tab. Closed, it opens. Open, it puts the highlighted suggestion into the line, and pressed
    /// again the next or previous one; a lone suggestion is picked outright. Returns the new line, or null when
    /// the line stays as it is.
    /// </summary>
    public (string Line, int Caret)? Tab(string line, int caret, bool reverse)
    {
        if (!IsOpen)
        {
            _dismissedStart = -1;
            Show(_completion.Suggest(line, caret, MaxItems, all: true), line);
            return Suggestions.Items.Count == 1 ? Accept() : null;
        }
        if (Suggestions.Total == 1)
            return Accept();
        if (_previewing || (reverse && !Navigated))
            Move(reverse ? -1 : 1);
        _previewing = true;
        Navigated = false;              // the line already holds it, so Enter runs the line
        Revision++;
        return Insert(Suggestions.Items[Selected].Text);
    }

    /// <summary>Put a suggestion into the line, followed by a space, and close.</summary>
    public (string Line, int Caret)? Accept(int index = -1)
    {
        if (!IsOpen)
            return null;
        string text = Suggestions.Items[index >= 0 ? Math.Min(index, Suggestions.Items.Count - 1) : Selected].Text;
        string after = _line[Math.Min(Suggestions.End, _line.Length)..];
        (string Line, int Caret) result = Insert(after.StartsWith(' ') || text.EndsWith('/') ? text : text + " ");
        Close();
        return result;
    }

    private (string Line, int Caret) Insert(string text)
    {
        int start = Math.Min(Suggestions.Start, _line.Length), end = Math.Clamp(Suggestions.End, start, _line.Length);
        return (_line[..start] + text + _line[end..], start + text.Length);
    }

    private void Show(CompletionSuggestions suggestions, string line)
    {
        if (!IsOpen && suggestions.Items.Count == 0)
            return;
        Suggestions = suggestions;
        _line = line;
        Selected = 0;
        Navigated = _previewing = false;
        Revision++;
    }

    /// <summary>
    /// The first of <paramref name="rows"/> lines to draw so that the highlighted one shows, moving as little as
    /// possible from <paramref name="top"/>.
    /// </summary>
    public static int ScrollTop(int top, int selected, int count, int rows)
    {
        if (rows <= 0 || count <= rows)
            return 0;
        if (selected < top)
            top = selected;
        else if (selected >= top + rows)
            top = selected - rows + 1;
        return Math.Clamp(top, 0, count - rows);
    }
}
