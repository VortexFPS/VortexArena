using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Diagnostics;
using VortexArena.Common.Services;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using VortexArena.Common.Config;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The Godot-free half of the console's drawer, filter rail, inspector and watch strip.</summary>
public class ConsoleUxTests
{
    private readonly CvarService _cvars = new();
    private readonly ConfigInterpreter _interp;
    private readonly List<string> _output = new();
    private readonly ConsoleCommands _commands;

    public ConsoleUxTests()
    {
        _interp = new ConfigInterpreter(_cvars, _ => null);
        _commands = new ConsoleCommands(_interp, _cvars, _output.Add);
        _cvars.Register("crosshair", "3", CvarFlags.Save, "which crosshair to draw");
        _cvars.Register("crosshair_color", "1 0 0", CvarFlags.Save, "colour of the crosshair");
        _cvars.Register("cl_crosshair_fade", "0");
        _cvars.Register("cl_bobcycle", "0");
        _cvars.Register("rcon_password", "", CvarFlags.Private);
    }

    private CompletionDrawer Drawer() => new(_commands.Completion);

    // ---- fuzzy ranking ----

    [Fact]
    public void Fuzzy_RanksExactThenPrefixThenWordThenInsideThenSpread()
    {
        int[] scores =
        {
            FuzzyMatch.Score("fade", "fade"), FuzzyMatch.Score("fade_time", "fade"),
            FuzzyMatch.Score("cl_fade", "fade"), FuzzyMatch.Score("crossfader", "fade"),
            FuzzyMatch.Score("f_a_d_e", "fade"), FuzzyMatch.Score("gravity", "fade"),
        };
        Assert.Equal(scores.OrderByDescending(s => s), scores);
        Assert.Equal(scores.Length, scores.Distinct().Count());
        Assert.Equal(FuzzyMatch.None, scores[^1]);
    }

    [Fact]
    public void Fuzzy_PositionsPointAtTheMatchedLetters()
    {
        Assert.Equal(new[] { 3, 4, 5 }, FuzzyMatch.Positions("cl_bobcycle", "BOB"));
        int[] spread = FuzzyMatch.Positions("crosshair_color", "crcol");
        Assert.Equal("crcol", string.Concat(spread.Select(i => "crosshair_color"[i])));
        Assert.Equal(spread.Order(), spread);
        Assert.Equal(new[] { 10, 11, 12 }, spread[2..]);       // the word "color", not letters picked up earlier
        Assert.Empty(FuzzyMatch.Positions("crosshair", "zz"));
    }

    [Fact]
    public void Fuzzy_TwoLettersAreNotSpreadOverAName()
        => Assert.Equal(FuzzyMatch.None, FuzzyMatch.Score("crosshair_color", "cc"));

    // ---- the drawer ----

    [Fact]
    public void Suggest_CarriesValueDefaultAndDescription()
    {
        _cvars.Set("crosshair", "7");
        CompletionSuggestions found = _commands.Completion.Suggest("crossh", 6, 50);
        Assert.Equal(new[] { "crosshair", "crosshair_color", "cl_crosshair_fade" }, found.Items.Select(i => i.Text));
        CompletionItem first = found.Items[0];
        Assert.Equal(("cvar", "7", "3", true), (first.Chip, first.Value, first.Default, first.Modified));
        Assert.Equal("which crosshair to draw", first.Description);
        Assert.False(found.Items[1].Modified);
    }

    [Fact]
    public void Suggest_NeverShowsAPrivateValue()
    {
        _cvars.Set("rcon_password", "hunter2");
        CompletionItem item = Assert.Single(_commands.Completion.Suggest("rcon_pass", 9, 50).Items);
        Assert.DoesNotContain("hunter2", item.ToString());
    }

    [Fact]
    public void Suggest_SaysWhatKindEachThingIs()
    {
        _interp.ExecuteLine("alias zz_alias \"echo hi\"");
        Assert.Equal("alias", Assert.Single(_commands.Completion.Suggest("zz_al", 5, 5).Items).Chip);
        Assert.Contains(_commands.Completion.Suggest("cvarl", 5, 5).Items, i => i is { Text: "cvarlist", Chip: "cmd" });
    }

    [Fact]
    public void Drawer_ClosedLeavesTheArrowsToTheHistory()
    {
        CompletionDrawer drawer = Drawer();
        Assert.False(drawer.Move(1));
        Assert.False(drawer.Dismiss());
        drawer.OnTyped("", 0);
        Assert.False(drawer.IsOpen);
        drawer.OnTyped("crossh", 6);
        Assert.True(drawer.Move(1));
    }

    [Fact]
    public void Drawer_EnterOnlyPicksAfterTheArrowsMoved()
    {
        CompletionDrawer drawer = Drawer();
        drawer.OnTyped("crosshair", 9);
        Assert.True(drawer.IsOpen);
        Assert.False(drawer.Navigated);
        drawer.Move(1);
        Assert.True(drawer.Navigated);
        Assert.Equal(("crosshair_color ", 16), drawer.Accept());
        Assert.False(drawer.IsOpen);
    }

    [Fact]
    public void Drawer_ArrowsWrap()
    {
        CompletionDrawer drawer = Drawer();
        drawer.OnTyped("crossh", 6);
        drawer.Move(-1);
        Assert.Equal(drawer.Suggestions.Items.Count - 1, drawer.Selected);
        drawer.Move(1);
        Assert.Equal(0, drawer.Selected);
    }

    [Fact]
    public void Drawer_TabStepsThroughAndShiftTabGoesBack()
    {
        CompletionDrawer drawer = Drawer();
        Assert.Null(drawer.Tab("crossh", 6, reverse: false));       // the first Tab opens it
        Assert.True(drawer.IsOpen);
        Assert.Equal("crosshair", drawer.Tab("crossh", 6, false)!.Value.Line);
        Assert.Equal("crosshair_color", drawer.Tab("crosshair", 9, false)!.Value.Line);
        Assert.Equal("crosshair", drawer.Tab("crosshair_color", 15, true)!.Value.Line);
        Assert.False(drawer.Navigated);                             // Enter now runs the line
    }

    [Fact]
    public void Drawer_TabPicksALoneSuggestionAtOnce()
        => Assert.Equal(("cl_bobcycle ", 12), Drawer().Tab("cl_bobc", 7, false));

    [Fact]
    public void Drawer_EscapeKeepsItClosedForThatWordOnly()
    {
        CompletionDrawer drawer = Drawer();
        drawer.OnTyped("crossh", 6);
        Assert.True(drawer.Dismiss());
        drawer.OnTyped("crossha", 7);
        Assert.False(drawer.IsOpen);
        drawer.OnTyped("crossha;cl_b", 12);
        Assert.True(drawer.IsOpen);
    }

    [Fact]
    public void Drawer_KeepsWhatFollowsTheCaret()
    {
        CompletionDrawer drawer = Drawer();
        drawer.OnTyped("crossh 5", 6);
        Assert.Equal(("crosshair 5", 9), drawer.Accept());
    }

    [Theory]
    [InlineData(0, 3, 20, 8, 0)]
    [InlineData(0, 8, 20, 8, 1)]
    [InlineData(5, 2, 20, 8, 2)]
    [InlineData(5, 19, 20, 8, 12)]
    [InlineData(5, 2, 4, 8, 0)]
    public void Drawer_ScrollTopFollowsTheHighlight(int top, int selected, int count, int rows, int expected)
        => Assert.Equal(expected, CompletionDrawer.ScrollTop(top, selected, count, rows));

    // ---- channels and timestamps ----

    [Theory]
    [InlineData(LogLevel.Info, "[NetGame] connected", ConsoleChannel.Net)]
    [InlineData(LogLevel.Info, "^3[net.trace]^7 seq 5", ConsoleChannel.Net)]
    [InlineData(LogLevel.Help, "[hitch] 48 ms", ConsoleChannel.Perf)]
    [InlineData(LogLevel.Info, "[Legacy] protocol 7", ConsoleChannel.Legacy)]
    [InlineData(LogLevel.Help, "\u0001^2someone^7: gg", ConsoleChannel.Chat)]
    [InlineData(LogLevel.Warn, "[NetGame] resend", ConsoleChannel.Errors)]
    [InlineData(LogLevel.Severe, "anything", ConsoleChannel.Errors)]
    [InlineData(LogLevel.Help, "error: no such map", ConsoleChannel.Errors)]
    [InlineData(LogLevel.Help, "[Menu] opened", ConsoleChannel.System)]
    [InlineData(LogLevel.Help, "network is a word here", ConsoleChannel.System)]
    [InlineData(LogLevel.Help, "", ConsoleChannel.System)]
    public void Channel_IsWorkedOutFromLevelAndTag(LogLevel level, string text, ConsoleChannel expected)
        => Assert.Equal(expected, ConsoleChannels.Classify(level, text));

    [Fact]
    public void Channel_NamedByTheCallerWins()
        => Assert.Equal(ConsoleChannel.Chat, ConsoleChannels.Classify(LogLevel.Warn, "[net] x", ConsoleChannel.Chat));

    [Fact]
    public void Log_RecordsChannelTimeAndOrder()
    {
        var seen = new List<LogEntry>();
        string mark = Guid.NewGuid().ToString();
        void Record(LogEntry e) { if (e.Message.Contains(mark)) lock (seen) seen.Add(e); }
        Log.EntryRecorded += Record;
        try
        {
            Log.Help(mark + " a", ConsoleChannel.Chat);
            Log.Help(mark + " b");
        }
        finally
        {
            Log.EntryRecorded -= Record;
        }
        Assert.Equal(new ConsoleChannel?[] { ConsoleChannel.Chat, null }, seen.Select(e => e.Channel));
        Assert.True(seen[1].Sequence > seen[0].Sequence);
        Assert.InRange((DateTime.UtcNow - seen[0].TimeUtc).TotalSeconds, 0, 60);
    }

    [Fact]
    public void Timestamps_FormatAndCycle()
    {
        var at = new DateTime(2026, 1, 2, 3, 4, 5, 67);
        Assert.Equal("", ConsoleTimestamps.Format(at, 0));
        Assert.Equal("03:04:05", ConsoleTimestamps.Format(at, 1));
        Assert.Equal("03:04:05.067", ConsoleTimestamps.Format(at, 2));
        Assert.Equal(new[] { 1, 2, 0 }, new[] { 0, 1, 2 }.Select(ConsoleTimestamps.Next));
    }

    // ---- filtering ----

    private static ConsoleLine Add(ConsoleLineStore store, ConsoleChannel channel, string text, bool reply = false, bool seen = true)
        => store.Add(DateTime.UtcNow, channel, LogLevel.Help, text, reply, seen);

    [Fact]
    public void Filter_HidesNothingForGood()
    {
        var store = new ConsoleLineStore(100);
        var filter = new ConsoleFilter();
        Add(store, ConsoleChannel.Chat, "^1alice^7: hello");
        Add(store, ConsoleChannel.Net, "[net] hello");
        Add(store, ConsoleChannel.System, "map loaded");

        Assert.True(filter.Set(ConsoleChannel.Chat, "", store.LastId));
        Add(store, ConsoleChannel.Net, "[net] later");
        Assert.Equal(new[] { "alice: hello" }, store.Select(filter, 100).Select(l => l.Plain));

        filter.Set(null, "HELLO", store.LastId);
        Assert.Equal(2, store.Select(filter, 100).Count);
        filter.Set(null, "hello net", store.LastId);            // every word has to be there
        Assert.Single(store.Select(filter, 100));

        filter.Set(null, "", store.LastId);
        Assert.False(filter.IsActive);
        Assert.Equal(4, store.Select(filter, 100).Count);
        Assert.False(filter.Set(null, "  ", store.LastId));
    }

    [Fact]
    public void Filter_LetsTheReplyToANewCommandThrough()
    {
        var store = new ConsoleLineStore(100);
        var filter = new ConsoleFilter();
        ConsoleLine before = Add(store, ConsoleChannel.System, "old reply", reply: true);
        filter.Set(ConsoleChannel.Chat, "", store.LastId);
        Assert.False(filter.Shows(before));
        Assert.True(filter.Shows(Add(store, ConsoleChannel.System, "new reply", reply: true)));
        Assert.False(filter.Shows(Add(store, ConsoleChannel.System, "not a reply")));
    }

    [Fact]
    public void Store_CountsUnreadPerChannelAndKeepsErrorsUntilOpened()
    {
        var store = new ConsoleLineStore(100);
        Add(store, ConsoleChannel.Chat, "seen");
        Add(store, ConsoleChannel.Chat, "unseen", seen: false);
        Add(store, ConsoleChannel.Errors, "on screen, still counted");
        Assert.Equal((1, 1), (store.Unread(ConsoleChannel.Chat), store.Unread(ConsoleChannel.Errors)));
        store.MarkSeen(null);
        Assert.Equal((0, 1), (store.Unread(ConsoleChannel.Chat), store.Unread(ConsoleChannel.Errors)));
        store.MarkSeen(ConsoleChannel.Errors);
        Assert.Equal(0, store.Unread(ConsoleChannel.Errors));
        Assert.Equal(new[] { "", "7", "99", "99+" }, new[] { 0, 7, 99, 100 }.Select(ConsoleChannels.Badge));
    }

    [Fact]
    public void Store_DropsTheOldestAndReloadKeepsTheCounts()
    {
        var store = new ConsoleLineStore(3);
        for (int i = 0; i < 5; i++)
            Add(store, ConsoleChannel.Net, "line " + i, seen: false);
        Assert.Equal(new[] { "line 2", "line 3", "line 4" }, store.Select(new ConsoleFilter(), 10).Select(l => l.Text));
        Assert.Equal(new[] { "line 4" }, store.Select(new ConsoleFilter(), 1).Select(l => l.Text));

        long last = store.LastId;
        store.Reload(keepUnread: true, () => Add(store, ConsoleChannel.Errors, "again"));
        Assert.Equal((1, 5, 0), (store.Count, store.Unread(ConsoleChannel.Net), store.Unread(ConsoleChannel.Errors)));
        Assert.True(store.LastId > last);
    }

    [Fact]
    public void ParagraphMap_FindsAFrozenLineAgain()
    {
        var map = new ConsoleParagraphMap();
        map.Append(10, 1);
        map.Append(12, 3);
        map.Append(15, 1);
        Assert.Equal(12, map.IdAt(2));
        Assert.Equal(1, map.ParagraphFor(12));
        Assert.Equal(4, map.ParagraphFor(13));      // hidden by the filter: the next one shown
        Assert.Equal(4, map.ParagraphFor(99));
        Assert.Equal(1, map.CountAfter(12));
        map.TrimStart(2);
        Assert.Equal((3, 0), (map.Count, map.ParagraphFor(12)));

        var scroll = new ConsoleScrollState(100);
        scroll.Hold(map.CountAfter(12));
        Assert.True(scroll.IsFrozen);
        scroll.OnAppended(2);
        Assert.Equal(3, scroll.UnreadLines);
    }

    [Fact]
    public void Highlight_StepsAroundTagsAndEscapedBrackets()
    {
        Assert.Equal("a [bgcolor=#2f6fb5]B[/bgcolor][color=red][bgcolor=#2f6fb5]c[/bgcolor][/color]d",
            ConsoleLineMarkup.Highlight("a B[color=red]c[/color]d", new[] { "bc" }));
        Assert.Equal("[bgcolor=#2f6fb5][lb]net[/bgcolor]] x", ConsoleLineMarkup.Highlight("[lb]net] x", new[] { "[net" }));
        Assert.Equal("[color=red]x[/color]", ConsoleLineMarkup.Highlight("[color=red]x[/color]", new[] { "color" }));
    }

    // ---- pins and macros ----

    [Fact]
    public void Pins_AreSavedInACvarAndReadBack()
    {
        _interp.ExecuteLine("pin fps; pin crosshair; pin CROSSHAIR");
        Assert.Equal(new[] { "fps", "crosshair" }, _commands.Pins.Watches);
        Assert.True(_cvars.IsArchived(ConsolePins.WatchesCvar));
        Assert.Equal(new[] { "fps", "crosshair" }, new ConsolePins(_cvars).Watches);
        _interp.ExecuteLine("unpin fps");
        Assert.Equal(new[] { "crosshair" }, _commands.Pins.Watches);
        _interp.ExecuteLine("unpin all");
        Assert.True(_commands.Pins.IsEmpty);
    }

    [Fact]
    public void Pin_RefusesUnknownAndPrivateNames()
    {
        _cvars.Set("rcon_password", "hunter2");
        _interp.ExecuteLine("pin no_such_cvar; pin rcon_password; macro leak rcon_password hunter2");
        Assert.True(_commands.Pins.IsEmpty);
        Assert.Equal(3, _output.Count);
    }

    [Fact]
    public void Watch_ReadsLiveValuesAndCvars()
    {
        var stats = ConsoleLiveStats.None with
        {
            PingMs = 42, Map = "stormkeep", Position = new(1.4f, -2, 3), Velocity = new(300, 400, 999),
        };
        string Read(string name) => _commands.Pins.Read(name, stats, 143.6f).Value;
        Assert.Equal(new[] { "144", "42 ms", "1 -2 3", "500 qu/s", "stormkeep", "3", "?" },
            new[] { "fps", "ping", "pos", "vel", "map", "crosshair", "gone" }.Select(Read));
        Assert.Equal("-", _commands.Pins.Read("ping", ConsoleLiveStats.None, 0).Value);
        _cvars.Set("crosshair", "4");
        Assert.True(_commands.Pins.Read("crosshair", stats, 0).Notable);
    }

    [Theory]
    [InlineData("say \"hello there\"; wait; crosshair 5")]
    [InlineData("echo 100% | a=b \\ $crosshair")]
    public void Macro_BodySurvivesTheConfigFile(string body)
    {
        _commands.Pins.SetMacro("test", body);
        // As the config file writes a cvar and reads it back.
        string line = $"seta {ConsolePins.MacrosCvar} \"{_cvars.GetString(ConsolePins.MacrosCvar)}\"";
        var cvars = new CvarService();
        new ConfigInterpreter(cvars, _ => null).ExecuteLine(line);
        Assert.Equal(new ConsoleMacro("test", body), Assert.Single(new ConsolePins(cvars).Macros));
    }

    [Fact]
    public void Macro_CommandsAddChangeAndRemove()
    {
        _interp.ExecuteLine("macro fast \"crosshair 5; cl_bobcycle 1\"");
        _interp.ExecuteLine("macro slow crosshair 1");
        Assert.Equal(new[] { new ConsoleMacro("fast", "crosshair 5; cl_bobcycle 1"), new ConsoleMacro("slow", "crosshair 1") },
            _commands.Pins.Macros);
        _interp.ExecuteLine(_commands.Pins.FindMacro("FAST")!.Value.Body);
        Assert.Equal(("5", "1"), (_cvars.GetString("crosshair"), _cvars.GetString("cl_bobcycle")));
        _interp.ExecuteLine("macro slow crosshair 2");
        Assert.Equal("crosshair 2", _commands.Pins.FindMacro("slow")!.Value.Body);
        _interp.ExecuteLine("unmacro fast; unmacro slow");
        Assert.Empty(_commands.Pins.Macros);
    }

    [Fact]
    public void Macro_ParsingSkipsWhatMakesNoSense()
        => Assert.Equal(new[] { new ConsoleMacro("ok", "echo 1") },
            ConsolePins.ParseMacros("|=x|bad name=echo|empty=|ok=echo 1|OK=echo 2|nothing"));

    // ---- inspector ----

    [Fact]
    public void Inspector_WorksOnlyWhileOpenAndTenTimesASecond()
    {
        var state = new ConsoleInspectorState();
        Assert.False(state.Tick(0));
        Assert.False(state.Update(consoleOpen: false, shown: true));
        Assert.False(state.Update(consoleOpen: true, shown: false));
        Assert.False(state.Tick(1));
        Assert.True(state.Update(true, true));

        int redraws = 0;
        for (int frame = 0; frame < 144 * 2; frame++)
            if (state.Tick(10 + frame / 144.0))
                redraws++;
        Assert.InRange(redraws, 18, 21);

        Assert.True(state.Update(false, true));
        Assert.False(state.Tick(1000));
    }

    [Fact]
    public void Inspector_WidthGivesWayOnANarrowConsole()
    {
        Assert.Equal(320f, ConsoleInspectorState.Width(1900, 8));
        Assert.Equal(240f, ConsoleInspectorState.Width(600, 8));
        Assert.Equal(0f, ConsoleInspectorState.Width(400, 8));
    }

    [Fact]
    public void FrameStats_SummariseFpsAndOnePercentLow()
    {
        var frames = new ConsoleFrameStats();
        Assert.Equal(default, frames.Summarise());
        for (int i = 0; i < 198; i++)
            frames.Add(10);
        frames.Add(40);
        frames.Add(60);
        (float fps, float mean, float worst, float low) = frames.Summarise();
        Assert.Equal(60f, worst);
        Assert.Equal(20f, low, 2);                  // the two slowest frames average 50 ms
        Assert.Equal(10.4f, mean, 2);
        Assert.InRange(fps, 80, 90);                // 500 ms: 60 + 40 + 40 × 10
        frames.Add(double.NaN);
        frames.Add(-1);
        Assert.Equal(200, frames.Count);
        for (int i = 0; i < 1000; i++)
            frames.Add(5);
        Assert.Equal((ConsoleFrameStats.Capacity, 5f), (frames.Count, frames.Summarise().WorstMs));
    }

    [Fact]
    public void RateMeter_MeasuresAndStartsAgainOnANewConnection()
    {
        var meter = new ConsoleRateMeter();
        meter.Update(0, 0, 0);
        Assert.Equal(-1, meter.InKbps);
        meter.Update(1, 12_500, 1_250);
        Assert.Equal((100.0, 10.0), (meter.InKbps, meter.OutKbps));
        meter.Update(2, 50, 50);
        Assert.Equal(-1, meter.InKbps);
        meter.Update(3, -1, -1);
        Assert.Equal(-1, meter.OutKbps);
    }

    [Fact]
    public void QuickCvars_ListsChangedOnesAndSearchesTheRest()
    {
        _cvars.Register("slowmo", "1");
        _cvars.Set("crosshair", "9");
        _cvars.Set("rcon_password", "hunter2");
        Assert.Equal(new[] { "slowmo", "crosshair" }, ConsoleQuickCvars.Select(_cvars, "", 50, out _));
        Assert.Equal(new[] { "crosshair", "cl_crosshair_fade", "crosshair_color" },
            ConsoleQuickCvars.Select(_cvars, "crosshair", 50, out _));
        Assert.Single(ConsoleQuickCvars.Select(_cvars, "crosshair", 1, out int total));
        Assert.Equal(3, total);
        Assert.Empty(ConsoleQuickCvars.Select(_cvars, "rcon_password", 50, out _));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("a \"quoted\" $crosshair \\ value; echo no")]
    public void QuickCvars_SetsExactlyWhatWasTyped(string value)
    {
        _interp.ExecuteLine(ConsoleQuickCvars.SetCommand("cl_bobcycle", value));
        Assert.Equal(value, _cvars.GetString("cl_bobcycle"));
    }
}
