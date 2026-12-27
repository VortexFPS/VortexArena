using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using VortexArena.Common.Config;
using VortexArena.Common.Services;
using VortexArena.Engine.Console;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The console overhaul: scroll freeze, emblem sizing, cvar lines, completion, ghost text, line edits
/// and secret masking. All of it is the Godot-free half; the overlay only applies these answers.</summary>
public class ConsoleOverhaulTests
{
    // ---- scroll freeze ---------------------------------------------------------------------------------------

    private const double Threshold = 9;

    [Fact]
    public void Scroll_FollowsUntilTheUserLeavesTheBottom()
    {
        var scroll = new ConsoleScrollState(100);
        scroll.OnAppended(5);
        Assert.False(scroll.IsFrozen);
        Assert.Equal(0, scroll.UnreadLines);            // a following view has already shown them

        scroll.OnScrolled(value: 796, max: 1000, page: 200, Threshold);
        Assert.False(scroll.IsFrozen);                  // 4 px off the bottom: rounding, not intent

        scroll.OnScrolled(value: 782, max: 1000, page: 200, Threshold);
        Assert.True(scroll.IsFrozen);                   // one 18 px line up
    }

    [Fact]
    public void Scroll_CountsUnreadWhileFrozen_AndClearsAtTheBottom()
    {
        var scroll = new ConsoleScrollState(100);
        scroll.OnScrolled(100, 1000, 200, Threshold);
        Assert.Equal("↓ Jump to bottom", scroll.BadgeText);
        scroll.OnAppended(1);
        Assert.Equal("↓ 1 new line", scroll.BadgeText);
        scroll.OnAppended(13);
        Assert.Equal("↓ 14 new lines", scroll.BadgeText);

        scroll.OnScrolled(300, 1000, 200, Threshold);   // still up: moving around keeps the count
        Assert.Equal(14, scroll.UnreadLines);

        scroll.OnScrolled(800, 1000, 200, Threshold);
        Assert.False(scroll.IsFrozen);
        Assert.Equal(0, scroll.UnreadLines);
    }

    [Fact]
    public void Scroll_TextShorterThanTheView_NeverFreezes()
    {
        var scroll = new ConsoleScrollState(100);
        scroll.OnScrolled(0, 50, 200, Threshold);
        Assert.False(scroll.IsFrozen);
    }

    [Fact]
    public void Trim_WhileFollowing_WorksInBatchesDownToTheCap()
    {
        var scroll = new ConsoleScrollState(2048);
        int atSlack = 2048 + ConsoleScrollState.FollowSlack;
        Assert.Equal(0, scroll.LinesToTrim(atSlack, 0));
        Assert.Equal(ConsoleScrollState.FollowSlack + 1, scroll.LinesToTrim(atSlack + 1, 0));
    }

    [Fact]
    public void Trim_WhileFrozen_NeverTakesTheLineBeingRead()
    {
        var scroll = new ConsoleScrollState(2048);
        scroll.OnScrolled(0, 10000, 200, Threshold);
        int count = 2048 + ConsoleScrollState.FrozenSlack + 1;
        Assert.False(scroll.TrimDue(count - 1));
        Assert.True(scroll.TrimDue(count));
        Assert.Equal(0, scroll.LinesToTrim(count, firstVisibleLine: 0));
        Assert.Equal(700, scroll.LinesToTrim(count, firstVisibleLine: 700));
        Assert.Equal(count - 2048, scroll.LinesToTrim(count, firstVisibleLine: 4000));

        int huge = 2048 * ConsoleScrollState.HardLimitFactor + 1;
        Assert.Equal(huge - 2048, scroll.LinesToTrim(huge, firstVisibleLine: 0));   // memory wins in the end
    }

    /// <summary>The whole loop as the overlay runs it, over lines of uneven height: whatever is at the top of
    /// the view must be the same line, at the same pixel, after thousands of lines arrive and old ones go.</summary>
    [Fact]
    public void Trim_WhileFrozen_KeepsTheSameTextAtTheSamePixel()
    {
        var scroll = new ConsoleScrollState(200);
        var lines = Enumerable.Range(0, 1500).Select(id => (Id: id, Height: id % 7 == 0 ? 36.0 : 18.0)).ToList();
        double Top(int line) => lines.Take(line).Sum(l => l.Height);

        double offset = Top(1200) + 5;
        scroll.OnScrolled(offset, Top(lines.Count), 400, Threshold);
        Assert.True(scroll.IsFrozen);

        bool trimmed = false;
        for (int id = 1500; id < 4000; id++)
        {
            lines.Add((id, id % 7 == 0 ? 36.0 : 18.0));
            scroll.OnAppended(1);
            if (scroll.TrimDue(lines.Count))
            {
                int first = ConsoleScrollState.FirstVisibleLine(lines.Count, offset, Top);
                int remove = scroll.LinesToTrim(lines.Count, first);
                offset = ConsoleScrollState.OffsetAfterTrim(offset, Top(remove));
                lines.RemoveRange(0, remove);
                trimmed |= remove > 0;
            }
            if (lines.Count % 50 == 0 || trimmed && id % 100 == 0)
            {
                int top = ConsoleScrollState.FirstVisibleLine(lines.Count, offset, Top);
                Assert.Equal(1200, lines[top].Id);
                Assert.Equal(5, offset - Top(top), 6);
            }
            if (lines.Count >= 200 * ConsoleScrollState.HardLimitFactor)
                break;
        }
    }

    [Fact]
    public void Trim_BatchAboveTheReader_ShiftsTheOffsetByExactlyWhatWasRemoved()
    {
        Assert.Equal(1000, ConsoleScrollState.OffsetAfterTrim(3304, 2304));
        Assert.Equal(0, ConsoleScrollState.OffsetAfterTrim(100, 2304));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(17.9, 0)]
    [InlineData(18, 1)]
    [InlineData(95, 5)]
    [InlineData(9999, 9)]
    public void FirstVisibleLine_FindsTheLineAtTheTop(double scroll, int expected)
        => Assert.Equal(expected, ConsoleScrollState.FirstVisibleLine(10, scroll, line => line * 18));

    [Fact]
    public void Jump_StartsWhereTheViewIs_AndEndsAtTheBottom()
    {
        Assert.Equal(100, ConsoleScrollState.JumpOffset(100, 900, 0));
        Assert.Equal(900, ConsoleScrollState.JumpOffset(100, 900, 1));
        double[] path = Enumerable.Range(0, 11).Select(i => ConsoleScrollState.JumpOffset(100, 900, i / 10.0)).ToArray();
        Assert.Equal(path.OrderBy(v => v), path);       // never backwards
    }

    // ---- emblem ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1920, 540, 512, 512)]       // the usual half-height console
    [InlineData(1920, 1080, 512, 512)]      // full screen
    [InlineData(3440, 720, 1024, 512)]      // ultrawide, and an image that is not square
    [InlineData(500, 900, 512, 512)]        // narrower than tall: the width is what limits it
    public void Emblem_KeepsItsProportions_AndStaysInside(float panelW, float panelH, float texW, float texH)
    {
        ConsoleRect rect = ConsoleLogoLayout.Fit(panelW, panelH, texW, texH);
        Assert.Equal(texW / texH, rect.Width / rect.Height, 3);
        Assert.True(rect.Height <= panelH * ConsoleLogoLayout.HeightFraction + 0.01f);
        Assert.True(rect.Width <= panelW * ConsoleLogoLayout.WidthFraction + 0.01f);
        Assert.InRange(rect.X, panelW * 0.4f, panelW - rect.Width);     // right of centre, clear of line starts
        Assert.Equal(panelH - rect.Y - rect.Height, rect.Y, 2);         // centred vertically
    }

    [Theory]
    [InlineData(0, 540, 512, 512)]
    [InlineData(1920, 0, 512, 512)]
    [InlineData(1920, 540, 0, 512)]
    [InlineData(float.NaN, 540, 512, 512)]
    public void Emblem_NothingToDraw_IsEmpty(float panelW, float panelH, float texW, float texH)
        => Assert.Equal(default, ConsoleLogoLayout.Fit(panelW, panelH, texW, texH));

    [Fact]
    public void Emblem_ArtIsInTheRepository_WhereTheOverlayLooksForIt()
    {
        string overlay = File.ReadAllText(Path.Combine(TestPaths.RepoRoot, "game", "console", "ConsoleOverlay.cs"));
        foreach (string art in new[] { "branding/vortex-arena-emblem.svg", "branding/vortex-arena-1024.png" })
        {
            Assert.True(File.Exists(Path.Combine(TestPaths.RepoRoot, art)), art);
            Assert.Contains("res://" + art, overlay);
        }
    }

    // ---- cvar lines ------------------------------------------------------------------------------------------

    private static (ConfigInterpreter Interp, CvarService Cvars, ConsoleCommands Commands, List<string> Output) Make()
    {
        var cvars = new CvarService();
        var interp = new ConfigInterpreter(cvars, _ => null);
        var output = new List<string>();
        return (interp, cvars, new ConsoleCommands(interp, cvars, output.Add), output);
    }

    [Fact]
    public void CvarLine_StockValue_IsDarkPlacesShape()
    {
        var (interp, cvars, _, output) = Make();
        cvars.Register("cl_bob", "0.01", CvarFlags.None, "view bobbing amount");
        interp.ExecuteLine("cl_bob");
        Assert.Equal("^3cl_bob^7 is \"0.01^7\" [\"0.01^7\"] view bobbing amount", Assert.Single(output));
    }

    [Fact]
    public void CvarLine_ChangedValue_IsHighlighted_AndFlagsAreNamed()
    {
        var (_, cvars, _, _) = Make();
        cvars.Register("cl_bob", "0.01", CvarFlags.Save | CvarFlags.Notify, "view bobbing amount");
        cvars.Set("cl_bob", "0.5");
        Assert.Equal("^3cl_bob^7 is ^2\"0.5^2\"^7 [\"0.01^7\"] ^8(changed, saved, notify)^7 view bobbing amount",
            CvarFormatter.Format(cvars, "cl_bob"));

        cvars.Register("sys_fixed", "1", CvarFlags.ReadOnly);
        Assert.Equal("read-only", CvarFormatter.Flags(cvars, "sys_fixed"));
    }

    [Theory]
    [InlineData("rcon_password")]
    [InlineData("help rcon_password")]
    [InlineData("cvar rcon_password")]
    [InlineData("which rcon_password")]
    [InlineData("cvarlist rcon")]
    [InlineData("search rcon_password")]
    [InlineData("cvar_changes rcon")]
    public void PrivateCvar_ValueIsNeverPrinted(string line)
    {
        var (interp, cvars, _, output) = Make();
        cvars.Register("rcon_password", "", CvarFlags.Private, "server admin password");
        cvars.Set("rcon_password", "hunter2");
        interp.ExecuteLine(line);
        Assert.Contains(output, l => l.Contains("rcon_password") && l.Contains(CvarFormatter.PrivateValue));
        Assert.DoesNotContain(output, l => l.Contains("hunter2"));
    }

    [Fact]
    public void CvarList_TakesWildcards_AndCountsWhatChanged()
    {
        var (interp, cvars, _, output) = Make();
        cvars.Register("g_balance_a", "1");
        cvars.Register("g_balance_b", "1");
        cvars.Register("cl_g_balance", "1");
        cvars.Set("g_balance_b", "2");
        interp.ExecuteLine("cvarlist g_balance*");
        Assert.Equal(3, output.Count);
        Assert.DoesNotContain(output, l => l.Contains("cl_g_balance"));
        Assert.Equal("2 cvar(s), ^21 changed^7 from the default", output[^1]);
    }

    [Fact]
    public void CmdList_DescribesCommands_AndTakesWildcards()
    {
        var (interp, _, _, output) = Make();
        interp.ExecuteLine("cmdlist cvar_reset*");
        Assert.Contains(output, l => l.StartsWith("^2cvar_reset^7: reset a cvar", StringComparison.Ordinal));
        interp.ExecuteLine("cmdlist *dump");
        Assert.Contains(output, l => l.StartsWith("^2condump^7: ", StringComparison.Ordinal));
        Assert.Equal("1 command(s)", output[^1]);
    }

    [Fact]
    public void Which_NamesEveryKindOfThing()
    {
        var (interp, cvars, commands, output) = Make();
        commands.FileLocateProvider = path => path == "gfx/conback.png" ? "core.pk3dir" : null;
        interp.DefineAlias("bye", "disconnect");
        cvars.Register("developer", "0");

        interp.ExecuteLine("which bye");
        Assert.Equal("alias   ^5bye^7: disconnect", Assert.Single(output));
        output.Clear();
        interp.ExecuteLine("which developer");
        Assert.Equal(2, output.Count);                  // a command and a cvar at once
        output.Clear();
        interp.ExecuteLine("which gfx/conback.png");
        Assert.Equal("gfx/conback.png -> core.pk3dir", Assert.Single(output));
        output.Clear();
        interp.ExecuteLine("which nonsense");
        Assert.Contains("not a command", Assert.Single(output));
    }

    // ---- value completion --------------------------------------------------------------------------------------

    [Fact]
    public void Hints_ComeFromTheDescription()
    {
        IReadOnlyList<CvarValueHint> hints = CvarValueHints.For("1", "1",
            "rcon authentication mode: 0 = plaintext (localhost), 1 = time HMAC-MD4, 2 = challenge HMAC-MD4");
        Assert.Equal(new[] { "0", "1", "2" }, hints.Select(h => h.Value));
        Assert.Equal("plaintext (localhost)", hints[0].Meaning);
        Assert.Equal("challenge HMAC-MD4", hints[2].Meaning);
    }

    [Fact]
    public void Hints_ReadQuotedValues()
    {
        // Xonotic's own cfg descriptions quote the values.
        IReadOnlyList<CvarValueHint> hints = CvarValueHints.For("3", "3",
            "enable this panel, \"1\" = show if not observing, \"2\" = show always, \"3\" = show only in Race/CTS if not observing");
        Assert.Equal(new[] { "1", "2", "3" }, hints.Select(h => h.Value));
        Assert.Equal("show always", hints[1].Meaning);
    }

    [Fact]
    public void Hints_SwitchAndPlainValue()
    {
        Assert.Equal(new[] { "off", "on" }, CvarValueHints.For("0", "1", "draw the thing").Select(h => h.Meaning));
        Assert.Equal(new[] { "90", "100" }, CvarValueHints.For("90", "100", "field of view").Select(h => h.Value));
        Assert.Equal("100", Assert.Single(CvarValueHints.For("100", "100", "")).Value);
        Assert.Empty(CvarValueHints.For("", "", ""));
        // One stray "2:" is not a list of values.
        Assert.Equal("800", Assert.Single(CvarValueHints.For("800", "800", "gravity, see note 2: units")).Value);
    }

    [Theory]
    [InlineData("cl_mode ")]
    [InlineData("set cl_mode ")]
    [InlineData("echo hi; cl_mode ")]
    [InlineData("echo hi;toggle cl_mode ")]
    public void Tab_AfterACvar_ListsItsValues(string line)
    {
        var (_, cvars, commands, _) = Make();
        cvars.Register("cl_mode", "0", CvarFlags.None, "0 = off, 1 = own team, 2 = everyone");
        cvars.Set("cl_mode", "2");
        CompletionOutcome tab = commands.Completion.Cycle(line, line.Length, reverse: false);
        Assert.Equal(line, tab.Line);
        Assert.Equal("^53^7 possible values:", tab.Output[0]);
        Assert.Contains("own team", tab.Output[2]);
        Assert.Contains("current", tab.Output[3]);

        tab = commands.Completion.Cycle(tab.Line, tab.Caret, reverse: false);
        Assert.Equal(line + "0", tab.Line);
    }

    [Fact]
    public void Tab_AfterSet_OffersOnlyCvars()
    {
        var (_, cvars, commands, _) = Make();
        cvars.Register("cvar_only", "1");
        Assert.Equal("set cvar_only ", commands.Completion.Complete("set cvar_", 9).Line);
    }

    [Fact]
    public void Tab_NeverShowsAPrivateValue()
    {
        var (_, cvars, commands, _) = Make();
        cvars.Register("rcon_password", "", CvarFlags.Private);
        cvars.Register("rcon_port", "1");
        cvars.Set("rcon_password", "hunter2");
        foreach (string line in new[] { "rcon_password ", "set rcon_password ", "rcon_p", "set rcon_p" })
        {
            CompletionOutcome tab = commands.Completion.Complete(line, line.Length);
            Assert.DoesNotContain("hunter2", tab.Line + string.Join("\n", tab.Output));
        }
        Assert.DoesNotContain("hunter2", commands.Completion.AppendCvarValue("rcon_password", 13).Line);
    }

    [Fact]
    public void Tab_GametypesAliasesAndVotes()
    {
        var (interp, _, commands, _) = Make();
        commands.Completion.GametypeNames = () => new[] { "ctf", "dm", "tdm" };
        commands.Completion.MapNames = () => new[] { "stormkeep", "xoylent" };
        interp.DefineAlias("zz_mine", "echo hi");
        Assert.Equal("gametype ctf ", commands.Completion.Complete("gametype c", 10).Line);
        Assert.Equal("vcall gametype tdm ", commands.Completion.Complete("vcall gametype t", 16).Line);
        Assert.Equal("vcall gotomap xoylent ", commands.Completion.Complete("vcall gotomap x", 15).Line);
        Assert.Equal("unalias zz_mine ", commands.Completion.Complete("unalias zz", 10).Line);
    }

    // ---- cycling ---------------------------------------------------------------------------------------------

    private static CommandCompletion ThreeCvars()
    {
        var (_, cvars, commands, _) = Make();
        foreach (string name in new[] { "zz_alpha", "zz_beta", "zz_gamma" })
            cvars.Register(name, "5");
        return commands.Completion;
    }

    [Fact]
    public void Tab_FirstExtendsToTheCommonPrefix_ThenCycles_AndShiftTabGoesBack()
    {
        CommandCompletion completion = ThreeCvars();
        CompletionOutcome o = completion.Cycle("z", 1, reverse: false);
        Assert.Equal("zz_", o.Line);
        Assert.NotEmpty(o.Output);

        var seen = new List<string>();
        foreach (bool reverse in new[] { false, false, true, true, false })
        {
            o = completion.Cycle(o.Line, o.Caret, reverse);
            Assert.Empty(o.Output);                     // the list is already on screen
            Assert.Equal(o.Line.Length, o.Caret);
            seen.Add(o.Line);
        }
        Assert.Equal(new[] { "zz_alpha", "zz_beta", "zz_alpha", "zz_gamma", "zz_alpha" }, seen);
    }

    [Fact]
    public void ShiftTab_First_ListsAndTakesTheLast()
    {
        CompletionOutcome o = ThreeCvars().Cycle("zz_", 3, reverse: true);
        Assert.Equal("zz_gamma", o.Line);
        Assert.NotEmpty(o.Output);
    }

    [Fact]
    public void Tab_AfterAnEdit_StartsOver_AndKeepsTheTail()
    {
        CommandCompletion completion = ThreeCvars();
        completion.Cycle("zz_", 3, false);
        Assert.Equal("zz_beta ", completion.Cycle("zz_b", 4, false).Line);

        CompletionOutcome o = completion.Cycle("zz_ 7", 3, false);
        o = completion.Cycle(o.Line, o.Caret, false);
        Assert.Equal(("zz_alpha 7", 8), (o.Line, o.Caret));
    }

    // ---- ghost text ------------------------------------------------------------------------------------------

    [Fact]
    public void Ghost_PrefersTheNewestHistoryLine_ThenTheShortestName()
    {
        CommandCompletion completion = ThreeCvars();
        string[] history = { "zz_beta 1", "zz_beta 2", "say hi" };
        Assert.Equal("eta 2", completion.Ghost("zz_b", 4, history));
        Assert.Equal("eta", completion.Ghost("zz_b", 4, null));
        Assert.Equal("beta", completion.Ghost("echo x; zz_", 11, null)[..4]);
        Assert.Equal("mma", completion.Ghost("set zz_ga", 9, null));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("z", 1)]            // one letter is not enough to guess from
    [InlineData("zz_b", 2)]         // the caret is not at the end
    [InlineData("say zz_b", 8)]     // free text, not a name
    [InlineData("zz_beta", 7)]      // complete already
    public void Ghost_StaysQuiet(string line, int caret)
        => Assert.Equal("", ThreeCvars().Ghost(line, caret, null));

    // ---- history and line editing ----------------------------------------------------------------------------

    [Fact]
    public void History_SearchThenUp_FetchesTheMatch_AndSurvivesASession()
    {
        var first = new ConsoleHistory();
        foreach (string line in new[] { "map stormkeep", "bot_number 4", "map xoylent", "kill" })
            first.Push(line);

        var history = new ConsoleHistory();
        history.Load(first.Save());
        Assert.Equal((2, "map xoylent"), history.FindBackwards("map"));
        Assert.Equal((0, "map stormkeep"), history.FindBackwards("map"));
        Assert.Equal("map stormkeep", history.Up("map"));
    }

    [Theory]
    [InlineData("set cl_bob 0.5", 14, "set cl_bob ", 11)]
    [InlineData("set cl_bob   ", 13, "set ", 4)]
    [InlineData("one two three", 7, "one  three", 4)]
    [InlineData("word", 0, "word", 0)]
    public void CtrlW_DeletesTheWordBeforeTheCaret(string text, int caret, string expected, int expectedCaret)
        => Assert.Equal((expected, expectedCaret), ConsoleLineEditing.DeleteWordBack(text, caret));

    [Fact]
    public void CtrlK_DeletesToTheEnd()
        => Assert.Equal(("set ", 4), ConsoleLineEditing.KillToEnd("set cl_bob 1", 4));

    // ---- secrets and chat --------------------------------------------------------------------------------------

    [Theory]
    [InlineData("rcon_password hunter2", "rcon_password ********")]
    [InlineData("set rcon_password \"hunter2 x\"", "set rcon_password ********")]
    [InlineData("rcon_password \"a;b\"; rcon status", "rcon_password ********; rcon status")]
    [InlineData("RCON_PASSWORD hunter2;kill", "RCON_PASSWORD ********;kill")]
    [InlineData("bind x \"rcon_password hunter2; rcon status\"", "bind x \"rcon_password ********")]
    [InlineData("rcon_password", "rcon_password")]
    [InlineData("say hello; kill", "say hello; kill")]
    public void Redact_MasksPrivateValues(string line, string expected)
        => Assert.Equal(expected, ConsoleRedaction.Redact(line, new CvarService().IsPrivate));

    [Fact]
    public void ChatLines_AreCyan_AndOtherPrintsAreUntouched()
    {
        Assert.Equal("^5^1Red^5: hello", ChatFormatting.ToConsoleLine("\x01^1Red^7: hello"));
        Assert.Equal("^5a ^^7 b", ChatFormatting.ToConsoleLine("\x01" + "a ^^7 b"));
        Assert.Equal("^7map loaded", ChatFormatting.ToConsoleLine("^7map loaded"));
        Assert.Equal("", ChatFormatting.ToConsoleLine(null));
    }
}
