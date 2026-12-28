using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using VortexArena.Common.Config;
using VortexArena.Engine.Simulation;

namespace VortexArena.Engine.Console;

/// <summary>What a Tab press turned the input line into, plus anything it wants echoed to the scrollback.</summary>
/// <param name="Line">The new input text.</param>
/// <param name="Caret">Where the caret should sit in <paramref name="Line"/>.</param>
/// <param name="Output">Lines to print (already carrying <c>^</c> colour codes), empty when Tab just completed.</param>
public readonly record struct CompletionOutcome(string Line, int Caret, IReadOnlyList<string> Output);

/// <summary>
/// Tab completion — the C# successor to DarkPlaces' <c>Con_CompleteCommandLine</c> (console.c:2898) together
/// with the <c>Cmd_Complete*</c>/<c>Cvar_Complete*</c> helpers it calls.
///
/// <para>The port previously completed a bare prefix against one flat pool of names and printed the matches as
/// a single run-on line. DP does considerably more, and all of it is what makes the console usable:</para>
///
/// <list type="bullet">
///   <item><b>Grouped, described results.</b> Matches are counted and printed per kind — "3 possible commands",
///     "12 possible variables", "2 possible aliases" — each entry with its help string (a cvar also shows its
///     value and default). Finding out what <c>cl_bob</c> does is a Tab press, not a trip to the wiki.</item>
///   <item><b>Completion across all three groups at once.</b> The line advances to the longest prefix common to
///     every match, whatever kind it is, and only gains a trailing space when exactly one thing matched.</item>
///   <item><b>Argument completion.</b> DP reads <c>con_completion_&lt;command&gt;</c> to learn what a command's
///     first argument looks like: <c>exec</c> completes <c>*.cfg</c>, <c>playdemo</c> completes <c>*.dem</c>,
///     and the value <c>"map"</c> means map names (which is how Xonotic wires <c>chmap</c>, <c>gotomap</c>,
///     <c>vmap</c>…). <c>map</c>/<c>changelevel</c>/<c>devmap</c> are map-completing unconditionally.</item>
///   <item><b>Ctrl+Tab</b> appends a cvar's CURRENT value to its name, so you can edit it in place instead of
///     retyping it (<see cref="AppendCvarValue"/>).</item>
/// </list>
///
/// <para>Beyond DP: <see cref="Cycle"/> steps through an ambiguous result on repeated Tab / Shift+Tab, a cvar's
/// argument completes to the values it takes (<see cref="CvarValueHints"/>), and <see cref="Ghost"/> supplies the
/// faint suggestion drawn after the caret.</para>
///
/// <para>Two deliberate departures from DP. First, <c>bind</c>/<c>unbind</c> complete key names — DP has no such
/// rule and falls through to matching key names against cvars, which finds nothing; this is a port addition, not
/// parity. Second, a group with more than <see cref="CompactThreshold"/> matches is printed in DP's packed
/// <c>Con_DisplayList</c> columns (names only) instead of one described line each: a described dump of the 900
/// cvars starting <c>g_</c> would blow the scrollback away for no gain. Both are noted where they happen.</para>
///
/// <para>Godot-free: the filesystem and map catalog arrive as delegates, so this is unit-testable headlessly and
/// the overlay only has to render <see cref="CompletionOutcome.Output"/>.</para>
/// </summary>
public sealed partial class CommandCompletion
{
    /// <summary>Above this many matches in one group, print packed name-only columns instead of described lines.</summary>
    public const int CompactThreshold = 12;

    /// <summary>Hard cap on printed matches per group, so a stray bare Tab can't evict the whole scrollback.</summary>
    public const int MaxListed = 400;

    /// <summary>DP's token delimiters — completion starts after the nearest one before the caret.</summary>
    private static readonly char[] Delimiters = { '"', ';', ' ', '\'' };

    private readonly ConfigInterpreter _interp;
    private readonly CvarService _cvars;
    private readonly IReadOnlyList<string> _builtins;
    private readonly Func<string, string> _builtinHelp;

    /// <summary>
    /// DP <c>con_linewidth</c>: how many characters fit across the console, used to lay out the packed columns.
    /// The overlay keeps this in step with the real console width / <c>con_textsize</c>; 80 is a sane headless
    /// default.
    /// </summary>
    public int LineWidth { get; set; } = 80;

    /// <summary>Host hook: expand one glob (e.g. <c>*.cfg</c>, <c>models/player/*.iqm</c>) into matching content
    /// paths. Null → file-pattern completion is skipped and the generic name completion runs instead.</summary>
    public Func<string, IReadOnlyList<string>>? FileSearch { get; set; }

    /// <summary>Host hook: the installed map names, for <c>map</c>/<c>changelevel</c> and any command whose
    /// <c>con_completion_*</c> is <c>"map"</c>. Null → those fall back to generic name completion.</summary>
    public Func<IReadOnlyList<string>>? MapNames { get; set; }

    /// <summary>Host hook: bindable key names, for <c>bind</c>/<c>unbind</c> (a port addition — see the type
    /// remarks). Null → those fall back to generic name completion.</summary>
    public Func<IReadOnlyList<string>>? KeyNames { get; set; }

    /// <summary>Host hook: the display names of everyone on the server, colour codes included (DP
    /// <c>cl.scores[].name</c>). Null / empty at the menu, where there is nobody to complete.</summary>
    public Func<IReadOnlyList<string>>? NickNames { get; set; }

    /// <summary>Host hook: gametype short names, for <c>gametype</c>/<c>lsmaps</c>. Null → those fall back to
    /// generic name completion.</summary>
    public Func<IReadOnlyList<string>>? GametypeNames { get; set; }

    /// <summary>The names the first argument of a command takes, for commands with a list of their own
    /// (<c>unpin</c>: what is pinned).</summary>
    public Dictionary<string, Func<IReadOnlyList<string>>> ArgumentNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="interp">The command buffer whose commands + aliases are completed.</param>
    /// <param name="cvars">The cvar store whose names are completed (and whose values/help are printed).</param>
    /// <param name="builtins">Interpreter builtins (<c>set</c>, <c>exec</c>, …) — handled inside the dispatch
    /// switch, so they are not in <see cref="ConfigInterpreter.CommandNames"/> and must be folded in here.</param>
    /// <param name="builtinHelp">Help text for those builtins.</param>
    public CommandCompletion(ConfigInterpreter interp, CvarService cvars,
        IReadOnlyList<string> builtins, Func<string, string> builtinHelp)
    {
        _interp = interp ?? throw new ArgumentNullException(nameof(interp));
        _cvars = cvars ?? throw new ArgumentNullException(nameof(cvars));
        _builtins = builtins ?? Array.Empty<string>();
        _builtinHelp = builtinHelp ?? (_ => "");
    }

    // =============================================================================================
    //  Tab (DP Con_CompleteCommandLine)
    // =============================================================================================

    /// <summary>Complete the token ending at <paramref name="caret"/> in <paramref name="line"/>.</summary>
    public CompletionOutcome Complete(string line, int caret)
    {
        line ??= "";
        caret = Math.Clamp(caret, 0, line.Length);
        _matches = Array.Empty<string>();

        // DP: walk back to the nearest delimiter; everything from there to the caret is the token to complete.
        int pos = caret;
        while (--pos >= 0 && Array.IndexOf(Delimiters, line[pos]) < 0) { }
        pos++;

        string head = line[..pos];
        string token = line[pos..caret];
        string tail = line[caret..];        // chars after the cursor, restored onto the end (DP's s2)

        // ---- argument completion: first or second argument of commands with known argument catalogs ----
        // The command is the first word of the `;`-separated part the caret is in, not of the whole line.
        int segment = SegmentStart(line, caret);
        int space = line.IndexOf(' ', segment);
        if (space >= 0 && pos == space + 1)
        {
            string command = line[segment..space];
            if (TryCompleteArgument(command, token, head, tail, out CompletionOutcome argResult))
                return argResult;
        }
        else if (space >= 0 && pos > space + 1)
        {
            string command = line[segment..space];
            if (TryCompleteSecondArgument(command, line[(space + 1)..pos].Trim(), token, head, tail, out CompletionOutcome secondResult))
                return secondResult;
        }

        // ---- generic: commands, then variables, then aliases (DP's three Cmd_/Cvar_Complete* passes) ----
        var output = new List<string>();

        List<string> commands = MatchingCommands(token);
        List<string> variables = _cvars.Names.Where(n => Prefix(n, token))
                                             .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        List<string> aliases = _interp.Aliases.Keys.Where(n => Prefix(n, token))
                                             .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        List<string> nicks = MatchingNicks(token);

        int total = commands.Count + variables.Count + aliases.Count + nicks.Count;
        if (total == 0)
            return new CompletionOutcome(line, caret, output);      // nothing matched: line untouched

        // DP prints all four groups BEFORE editing the line, and only when there is something to choose from —
        // a unique match completes silently.
        if (total > 1)
        {
            EmitGroup(output, commands, token, "command", 's',
                n => FormatCommand(n));
            EmitGroup(output, variables, token, "variable", 's',
                n => "  " + CvarFormatter.Format(_cvars, n));
            EmitGroup(output, aliases, token, "alias", 'e',    // DP: "aliases", so the plural suffix is "es"
                n => $"  ^5{n}^7: {Ellipsis(_interp.Aliases[n], 100)}");
            EmitGroup(output, nicks, token, "nick", 's', n => "  " + n);
        }

        // The line advances to the longest prefix shared by EVERY match, across all four kinds.
        List<string> all = commands.Concat(variables).Concat(aliases).Concat(nicks).ToList();
        Remember(all, head, tail);
        string common = LongestCommonPrefix(all);
        string completed = common.Length >= token.Length ? common : token;
        if (total == 1)
            completed += ' ';                                   // DP appends a space after a unique completion

        string newLine = head + completed + tail;
        return new CompletionOutcome(newLine, head.Length + completed.Length, output);
    }

    // =============================================================================================
    //  repeated Tab / Shift+Tab (a port addition — DP reprints the list)
    // =============================================================================================

    // What the last Complete call matched, so Cycle can step through it.
    private IReadOnlyList<string> _matches = Array.Empty<string>();
    private string _matchHead = "", _matchTail = "";

    // The cycle in progress: the line and caret it last produced, and which match that was (-1 = none yet).
    private string? _cycleLine;
    private int _cycleCaret, _cycleIndex;

    private void Remember(IReadOnlyList<string> matches, string head, string tail)
    {
        _matches = matches;
        _matchHead = head;
        _matchTail = tail;
    }

    /// <summary>
    /// The Tab key. The first press is <see cref="Complete"/>: advance to the common prefix and list what
    /// matched. Pressing again with the line untouched steps through those matches, backwards when
    /// <paramref name="reverse"/> (Shift+Tab). Shift+Tab as the first press lists them and takes the last one.
    /// Editing the line, or moving the caret, starts over.
    /// </summary>
    public CompletionOutcome Cycle(string line, int caret, bool reverse)
    {
        line ??= "";
        IReadOnlyList<string> output = Array.Empty<string>();
        if (_cycleLine != line || _cycleCaret != caret || _matches.Count < 2)
        {
            CompletionOutcome first = Complete(line, caret);
            _cycleIndex = -1;
            _cycleLine = first.Line;
            _cycleCaret = first.Caret;
            if (!reverse || _matches.Count < 2)
                return first;
            output = first.Output;
        }

        int count = _matches.Count;
        _cycleIndex = reverse
            ? (_cycleIndex <= 0 ? count - 1 : _cycleIndex - 1)
            : (_cycleIndex + 1) % count;
        string match = _matches[_cycleIndex];
        _cycleLine = _matchHead + match + _matchTail;
        _cycleCaret = _matchHead.Length + match.Length;
        return new CompletionOutcome(_cycleLine, _cycleCaret, output);
    }

    // =============================================================================================
    //  the faint suggestion after the caret (a port addition)
    // =============================================================================================

    /// <summary>
    /// The rest of the line the user is probably typing, or "" for none. The newest history line that starts
    /// with what is typed wins; otherwise the shortest command, cvar or alias name (or cvar name after
    /// <c>set</c> and friends) that does. Only offered with the caret at the end of the line, because that is
    /// the only place it could be drawn and accepted.
    /// </summary>
    public string Ghost(string line, int caret, IReadOnlyList<string>? history)
    {
        if (string.IsNullOrWhiteSpace(line) || caret != line.Length)
            return "";

        if (history is not null)
            for (int i = history.Count - 1; i >= 0; i--)
                if (history[i].Length > line.Length && Prefix(history[i], line))
                    return history[i][line.Length..];

        int segment = SegmentStart(line, caret);
        string text = line[segment..];
        int space = text.IndexOf(' ');
        IEnumerable<string> names;
        if (space < 0)
            names = _interp.CommandNames.Concat(_builtins).Concat(_cvars.Names).Concat(_interp.Aliases.Keys);
        else if (CvarCommands.Contains(text[..space], StringComparer.OrdinalIgnoreCase)
                 && text.IndexOf(' ', space + 1) < 0)
            names = _cvars.Names;
        else
            return "";

        string token = text[(space + 1)..];
        if (token.Length < 2)
            return "";              // one letter matches hundreds of names; a guess would only flicker
        string? best = null;
        foreach (string name in names)
            if (name.Length > token.Length && Prefix(name, token)
                && (best is null || name.Length < best.Length
                    || (name.Length == best.Length && string.CompareOrdinal(name, best) < 0)))
                best = name;
        return best is null ? "" : best[token.Length..];
    }

    /// <summary>Where the command containing <paramref name="caret"/> starts: after the last <c>;</c> outside
    /// quotes, and any spaces that follow it.</summary>
    private static int SegmentStart(string line, int caret)
    {
        int start = 0;
        bool quoted = false;
        for (int i = 0; i < caret; i++)
        {
            if (line[i] == '"')
                quoted = !quoted;
            else if (line[i] == ';' && !quoted)
                start = i + 1;
        }
        while (start < caret && line[start] == ' ')
            start++;
        return start;
    }

    /// <summary>
    /// DP <c>Nicks_CompleteCountPossible</c> (console.c:2570): player names matching the prefix. Matched — and
    /// completed to — the COLOUR-STRIPPED name, because that is what a console argument wants:
    /// <c>kick ^1Play^7er</c> would have to be typed with the codes intact, while <c>kick Player</c> is what the
    /// server matches on. (DP re-attaches the colours because its nick completion is aimed at chat; here it is
    /// aimed at commands.) Nicks with spaces are quoted so they survive re-tokenizing.
    /// </summary>
    private List<string> MatchingNicks(string token)
    {
        if (NickNames is null || token.Length == 0)
            return new List<string>();      // a bare Tab must not dump the roster into the command list
        return NickNames()
            .Select(StripColors)
            .Where(n => n.Length > 0 && Prefix(n, token))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Drop Quake <c>^N</c> / <c>^xRGB</c> colour codes from a display name.</summary>
    private static string StripColors(string s)
        => VortexArena.Common.Diagnostics.Log.StripColors(s ?? "").Trim();

    /// <summary>Registered commands + interpreter builtins matching the prefix, deduped and sorted.</summary>
    private List<string> MatchingCommands(string token)
        => _interp.CommandNames.Concat(_builtins)
            .Where(n => Prefix(n, token))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// DP's per-group print: a <c>"\nN possible variables:"</c> header, then either one described line per match
    /// or — past <see cref="CompactThreshold"/> — the packed name-only columns (see the type remarks).
    /// </summary>
    private void EmitGroup(List<string> output, List<string> matches, string token,
        string noun, char pluralSuffix, Func<string, string> describe)
    {
        if (matches.Count == 0)
            return;

        string plural = matches.Count > 1 ? noun + pluralSuffix : noun;
        output.Add($"^5{matches.Count}^7 possible {plural}:");

        if (matches.Count > CompactThreshold)
        {
            foreach (string row in Columns(matches.Take(MaxListed).ToList(), LineWidth))
                output.Add(row);
            if (matches.Count > MaxListed)
                output.Add($"^8…and {matches.Count - MaxListed} more (narrow the prefix)^7");
            return;
        }

        foreach (string n in matches)
            output.Add(describe(n));
    }

    /// <summary>DP <c>Cmd_CompleteCommandPrint</c>'s line: <c>^2name^7: description</c>.</summary>
    private string FormatCommand(string name)
    {
        string help = _interp.CommandDescription(name);
        if (help.Length == 0)
            help = _builtinHelp(name);
        return help.Length > 0 ? $"  ^2{name}^7: {help}" : $"  ^2{name}^7";
    }

    // =============================================================================================
    //  argument completion (DP's con_completion_<command> block)
    // =============================================================================================

    /// <summary>Commands DP map-completes without needing a <c>con_completion_*</c> cvar.</summary>
    private static readonly string[] AlwaysMapCommands = { "map", "changelevel", "devmap", "chmap" };

    /// <summary>Subcommands of <c>maplist</c> offered on Tab completion.</summary>
    private static readonly string[] MaplistSubcommands = { "add", "cleanup", "list", "remove", "show", "shuffle" };

    /// <summary>Team targets offered on Tab completion for <c>team</c> / <c>selectteam</c>.</summary>
    private static readonly string[] TeamTargets = { "auto", "blue", "pink", "red", "spec", "yellow" };

    /// <summary>Commands whose first argument is a key name. A port addition: DP has no key completion, and its
    /// generic fallback matches <c>MOUSE1</c> against cvar names, which never hits.</summary>
    private static readonly string[] KeyCommands = { "bind", "unbind" };

    /// <summary>Commands whose first argument is a cvar name, and whose second is a value for it.</summary>
    private static readonly string[] CvarCommands =
        { "set", "seta", "setp", "set_temp", "seta_temp", "cvar", "cvar_reset", "unset", "toggle", "cycle",
          "inc", "dec", "settemp", "sendcvar", "addtolist", "removefromlist" };

    /// <summary>Those of <see cref="CvarCommands"/> that take no value after the name.</summary>
    private static readonly string[] CvarNameOnlyCommands = { "cvar_reset", "unset", "sendcvar" };

    /// <summary>Commands and cvars whose value is a gametype's short name.</summary>
    private static readonly string[] GametypeCommands = { "gametype", "g_gametype", "lsmaps", "maps", "listmaps" };

    /// <summary>The prefixes that carry another command as their first argument (<c>vcall gotomap …</c>).</summary>
    private static readonly string[] VoteCommands = { "vcall", "vdo", "rcon" };

    /// <summary>
    /// What one argument position takes: the names to choose from and how to list them. The one description of a
    /// command's arguments that both Tab (<see cref="Complete"/>) and the drawer (<see cref="Suggest"/>) read.
    /// </summary>
    /// <param name="Patterns">File patterns to search for instead of <paramref name="Names"/>.</param>
    /// <param name="Describe">The listing line of one name, null for names alone.</param>
    /// <param name="Meaning">What one name means, for the drawer; null when it has nothing to add.</param>
    private sealed record ArgumentRule(CompletionKind Kind, IEnumerable<string> Names, string Noun, string? Plural = null,
        Func<string, string>? Describe = null, bool Sort = true, string? Patterns = null, Func<string, string>? Meaning = null);

    private static ArgumentRule Maps(IEnumerable<string> names) => new(CompletionKind.Map, names, "map");

    private static ArgumentRule Modes(IEnumerable<string> names) => new(CompletionKind.Mode, names, "gametype");

    private bool TryCompleteArgument(string command, string token, string head, string tail, out CompletionOutcome result)
        => Apply(FirstArgument(command, head), token, head, tail, out result);

    private bool TryCompleteSecondArgument(string command, string firstArg, string token, string head, string tail,
        out CompletionOutcome result)
        => Apply(SecondArgument(command, firstArg, head), token, head, tail, out result);

    private bool Apply(ArgumentRule? rule, string token, string head, string tail, out CompletionOutcome result)
    {
        result = rule switch
        {
            null => default,
            { Patterns: { } patterns } => CompleteFiles(patterns, token, head, tail),
            _ => CompleteFromList(rule.Names, token, head, tail, rule.Noun, rule.Plural, rule.Describe, rule.Sort),
        };
        return rule is not null;
    }

    /// <summary>What the first argument of <paramref name="command"/> takes, null when nothing is known about it.</summary>
    private ArgumentRule? FirstArgument(string command, string head)
    {
        if (command.Equals("maplist", StringComparison.OrdinalIgnoreCase))
            return new ArgumentRule(CompletionKind.Value, MaplistSubcommands, "subcommand");

        if (command.Equals("team", StringComparison.OrdinalIgnoreCase)
            || command.Equals("selectteam", StringComparison.OrdinalIgnoreCase))
            return new ArgumentRule(CompletionKind.Value, TeamTargets, "team");

        if (ArgumentNames.TryGetValue(command, out Func<IReadOnlyList<string>>? named))
            return new ArgumentRule(CompletionKind.Value, named(), "name");

        // DP: `set con_completion_<command> "<patterns>"`; the literal "map" means map names.
        string patterns = _cvars.GetString("con_completion_" + command);

        if (AlwaysMapCommands.Contains(command, StringComparer.OrdinalIgnoreCase) || patterns == "map")
            return MapNames is null ? null : Maps(MapNames());

        if (KeyCommands.Contains(command, StringComparer.OrdinalIgnoreCase) && KeyNames is not null)
            return new ArgumentRule(CompletionKind.Key, KeyNames(), "key");

        if (patterns.Length > 0 && FileSearch is not null)
            return new ArgumentRule(CompletionKind.File, Array.Empty<string>(), "filename", Patterns: patterns);

        if (GametypeCommands.Contains(command, StringComparer.OrdinalIgnoreCase) && GametypeNames is not null)
            return Modes(GametypeNames());

        if (command.Equals("unalias", StringComparison.OrdinalIgnoreCase)
            || command.Equals("aliaslist", StringComparison.OrdinalIgnoreCase))
            return new ArgumentRule(CompletionKind.Alias, _interp.Aliases.Keys.ToList(), "alias", "aliases");

        if (CvarCommands.Contains(command, StringComparer.OrdinalIgnoreCase))
            return new ArgumentRule(CompletionKind.Cvar, _cvars.Names, "variable",
                Describe: n => "  " + CvarFormatter.Format(_cvars, n));

        return CvarValue(command, head);   // no argument rule — fall through to generic name completion
    }

    private ArgumentRule? SecondArgument(string command, string firstArg, string head)
    {
        if (command.Equals("maplist", StringComparison.OrdinalIgnoreCase)
            && (firstArg.Equals("add", StringComparison.OrdinalIgnoreCase)
                || firstArg.Equals("remove", StringComparison.OrdinalIgnoreCase))
            && MapNames is not null)
            return Maps(MapNames());

        if (VoteCommands.Contains(command, StringComparer.OrdinalIgnoreCase) && !firstArg.Contains(' '))
        {
            if (MapNames is not null
                && (firstArg.Equals("gotomap", StringComparison.OrdinalIgnoreCase)
                    || firstArg.Equals("nextmap", StringComparison.OrdinalIgnoreCase)
                    || AlwaysMapCommands.Contains(firstArg, StringComparer.OrdinalIgnoreCase)))
                return Maps(MapNames());
            if (GametypeNames is not null && firstArg.Equals("gametype", StringComparison.OrdinalIgnoreCase))
                return Modes(GametypeNames());
        }
        return CvarCommands.Contains(command, StringComparer.OrdinalIgnoreCase)
               && !CvarNameOnlyCommands.Contains(command, StringComparer.OrdinalIgnoreCase)
            ? CvarValue(firstArg, head)
            : null;
    }

    /// <summary>
    /// The values a cvar takes, each listed with its meaning when the help string gives one. A private cvar offers
    /// nothing: its value must not be put on screen.
    /// </summary>
    private ArgumentRule? CvarValue(string cvar, string head)
    {
        if (!_cvars.Has(cvar) || head.EndsWith('"') || head.EndsWith('\''))
            return null;
        if (_cvars.IsPrivate(cvar))
            return new ArgumentRule(CompletionKind.Value, Array.Empty<string>(), "value");
        if (GametypeCommands.Contains(cvar, StringComparer.OrdinalIgnoreCase) && GametypeNames is not null)
            return Modes(GametypeNames());

        string current = _cvars.GetString(cvar), initial = _cvars.GetDefault(cvar);
        var listed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var meanings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var values = new List<string>();
        foreach (CvarValueHint hint in CvarValueHints.For(current, initial, _cvars.GetDescription(cvar)))
        {
            var notes = new List<string>();
            if (hint.Meaning.Length > 0)
                notes.Add(hint.Meaning);
            if (hint.Value == current)
                notes.Add("^2current^7");
            if (hint.Value == initial)
                notes.Add("^8default^7");
            string typed = hint.Value.IndexOfAny(new[] { ' ', ';' }) >= 0 ? $"\"{hint.Value}\"" : hint.Value;
            values.Add(typed);
            meanings[typed] = StripColors(string.Join(", ", notes));
            listed[typed] = $"  ^3{typed}^7  {string.Join(", ", notes)}";
        }
        return new ArgumentRule(CompletionKind.Value, values, "value", Describe: v => listed[v], Sort: false,
            Meaning: v => meanings.GetValueOrDefault(v, ""));
    }

    /// <summary>Complete a token against a flat candidate list (map names, key names): the same
    /// common-prefix + list-on-ambiguity behaviour the generic path has.</summary>
    private CompletionOutcome CompleteFromList(IEnumerable<string> candidates, string token,
        string head, string tail, string noun, string? plural = null, Func<string, string>? describe = null,
        bool sort = true)
    {
        var output = new List<string>();
        IEnumerable<string> found = candidates.Where(n => Prefix(n, token))
                                              .Distinct(StringComparer.OrdinalIgnoreCase);
        List<string> matches = (sort ? found.OrderBy(n => n, StringComparer.OrdinalIgnoreCase) : found).ToList();
        Remember(matches, head, tail);
        if (matches.Count == 0)
            return new CompletionOutcome(head + token + tail, head.Length + token.Length, output);

        string completed;
        if (matches.Count == 1)
        {
            completed = matches[0] + " ";
        }
        else
        {
            output.Add($"^5{matches.Count}^7 possible {plural ?? noun + "s"}:");
            if (describe is not null && matches.Count <= CompactThreshold)
                output.AddRange(matches.Select(describe));
            else
                output.AddRange(Columns(matches.Take(MaxListed).ToList(), LineWidth));
            if (matches.Count > MaxListed)
                output.Add($"^8…and {matches.Count - MaxListed} more^7");
            string common = LongestCommonPrefix(matches);
            completed = common.Length >= token.Length ? common : token;
        }
        return new CompletionOutcome(head + completed + tail, head.Length + completed.Length, output);
    }

    /// <summary>
    /// DP's <c>con_completion_*</c> file completion: expand each space-separated glob, keep the results that
    /// start with the typed token, and complete to their common prefix. Directories are listed in blue with a
    /// trailing slash and a lone directory completes to <c>dir/</c>, exactly as DP does — so
    /// <c>playermodel models/pl&lt;Tab&gt;</c> walks into the folder rather than dead-ending.
    /// </summary>
    private CompletionOutcome CompleteFiles(string patterns, string token, string head, string tail)
    {
        var output = new List<string>();
        var files = new List<string>();
        var dirs = new List<string>();

        // A pattern containing '/' is absolute; a bare one searches the innermost directory the user typed.
        int slash = token.LastIndexOf('/');
        string dirPrefix = slash >= 0 ? token[..(slash + 1)] : "";

        foreach (string pattern in patterns.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string glob = pattern.Contains('/', StringComparison.Ordinal) ? pattern : dirPrefix + pattern;
            foreach (string path in FileSearch!(glob))
                if (Prefix(path, token) && !files.Contains(path, StringComparer.OrdinalIgnoreCase))
                    files.Add(path);
        }

        // DP also offers the directories under the innermost path, whatever the patterns were.
        foreach (string path in FileSearch!(dirPrefix + "*/"))
        {
            string d = path.TrimEnd('/');
            if (Prefix(d, token) && !dirs.Contains(d, StringComparer.OrdinalIgnoreCase))
                dirs.Add(d);
        }

        if (files.Count == 0 && dirs.Count == 0)
            return new CompletionOutcome(head + token + tail, head.Length + token.Length, output);

        files.Sort(StringComparer.OrdinalIgnoreCase);
        dirs.Sort(StringComparer.OrdinalIgnoreCase);

        string completed;
        if (files.Count == 0 && dirs.Count == 1)
        {
            completed = dirs[0] + "/";            // step into the folder (no space — you're still typing a path)
        }
        else if (files.Count == 1 && dirs.Count == 0)
        {
            completed = files[0] + " ";
        }
        else
        {
            output.Add($"^5{files.Count + dirs.Count}^7 possible filenames:");
            foreach (string d in dirs.Take(MaxListed))
                output.Add($"  ^4{d}^7/");
            foreach (string f in files.Take(MaxListed))
                output.Add("  " + f);
            var all = new List<string>(dirs.Count + files.Count);
            all.AddRange(dirs);
            all.AddRange(files);
            Remember(all, head, tail);
            string common = LongestCommonPrefix(all);
            completed = common.Length >= token.Length ? common : token;
        }
        return new CompletionOutcome(head + completed + tail, head.Length + completed.Length, output);
    }

    // =============================================================================================
    //  Ctrl+Tab (DP Key_Parse_CommonKeys' is_console && KM_CTRL branch)
    // =============================================================================================

    /// <summary>
    /// DP Ctrl+Tab: take the cvar name the caret is inside, jump to its end, and insert a space plus the cvar's
    /// CURRENT value — so <c>cl_bob^</c> becomes <c>cl_bob 0.02^</c>, ready to be edited into the new value
    /// instead of retyped. A no-op on a token that is not a live cvar.
    /// </summary>
    public CompletionOutcome AppendCvarValue(string line, int caret)
    {
        line ??= "";
        caret = Math.Clamp(caret, 0, line.Length);

        int start = caret;
        while (--start >= 0 && Array.IndexOf(Delimiters, line[start]) < 0) { }
        start++;

        int end = start;
        while (end < line.Length && Array.IndexOf(Delimiters, line[end]) < 0)
            end++;

        string name = line[start..end];
        if (name.Length == 0 || !_cvars.Has(name) || _cvars.IsPrivate(name))
            return new CompletionOutcome(line, caret, Array.Empty<string>());

        string value = _cvars.GetString(name);
        if (value.Length == 0)
            return new CompletionOutcome(line, end, Array.Empty<string>());

        string inserted = " " + value;
        string newLine = line[..end] + inserted + line[end..];
        return new CompletionOutcome(newLine, end + inserted.Length, Array.Empty<string>());
    }

    // =============================================================================================
    //  helpers
    // =============================================================================================

    private static bool Prefix(string name, string token)
        => token.Length == 0 || name.StartsWith(token, StringComparison.OrdinalIgnoreCase);

    /// <summary>The longest case-insensitive common prefix of the matches, spelled as it appears in the first
    /// one (so completing <c>CL_<c/>Tab</c> yields the store's own casing).</summary>
    public static string LongestCommonPrefix(IReadOnlyList<string> items)
    {
        if (items.Count == 0)
            return "";
        string first = items[0];
        int len = first.Length;
        for (int i = 1; i < items.Count; i++)
        {
            string s = items[i];
            int j = 0;
            while (j < len && j < s.Length && char.ToLowerInvariant(first[j]) == char.ToLowerInvariant(s[j]))
                j++;
            len = j;
            if (len == 0)
                break;
        }
        return first[..len];
    }

    /// <summary>
    /// DP <c>Con_DisplayList</c> (console.c:2452): pack names into equal-width columns across
    /// <paramref name="width"/> characters. Returns the rows.
    /// </summary>
    public static List<string> Columns(IReadOnlyList<string> items, int width)
    {
        var rows = new List<string>();
        if (items.Count == 0)
            return rows;

        int cellWidth = items.Max(s => s.Length) + 2;      // DP: maxlen + 1, +1 more so columns visibly separate
        int perRow = Math.Max(1, (width - 2) / cellWidth);

        var sb = new StringBuilder();
        for (int i = 0; i < items.Count; i++)
        {
            sb.Append(items[i]);
            bool lastInRow = (i % perRow) == perRow - 1 || i == items.Count - 1;
            if (lastInRow)
            {
                rows.Add(sb.ToString().TrimEnd());
                sb.Clear();
            }
            else
            {
                sb.Append(' ', cellWidth - items[i].Length);
            }
        }
        return rows;
    }

    private static string Ellipsis(string s, int max)
        => s.Length <= max ? s : s[..(max - 1)] + "…";
}
