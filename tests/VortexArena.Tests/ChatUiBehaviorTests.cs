using System.Collections.Generic;
using VortexArena.Engine.Console;
using Xunit;

namespace VortexArena.Tests;

public sealed class ChatUiBehaviorTests
{
    // -------------------------------------------------------------------------------------- ChatFormatting

    [Fact]
    public void ParseMessage_DetectsSoundTeamMaskAndStripsControlBytes()
    {
        var pub = ChatFormatting.ParseMessage("\x01^3Alice^7: hello\r");
        Assert.True(pub.PlaySound);
        Assert.False(pub.IsTeamChat);
        Assert.True(pub.IsChatMask);
        Assert.Equal("^3Alice^7: hello", pub.Text);

        var team = ChatFormatting.ParseMessage("\x01\x0d^1(^3Bob^1) ^7flag incoming\r");
        Assert.True(team.PlaySound);
        Assert.True(team.IsTeamChat);
        Assert.True(team.IsChatMask);
        Assert.Equal("^1(^3Bob^1) ^7flag incoming", team.Text);

        // Team mask fallback ('(' = 40) detects team chat even without \r.
        var maskTeam = ChatFormatting.ParseMessage("\x01^4(^7Cara^4) ^7on left");
        Assert.True(maskTeam.PlaySound);
        Assert.True(maskTeam.IsTeamChat);
        Assert.Equal("^4(^7Cara^4) ^7on left", maskTeam.Text);

        // Public say messages whose name/prefix starts with '(' must NOT be misclassified as team chat.
        var parensPublic1 = ChatFormatting.ParseMessage("\x01^3(1)Player^7: hello all");
        Assert.True(parensPublic1.PlaySound);
        Assert.False(parensPublic1.IsTeamChat);
        Assert.Equal("^3(1)Player^7: hello all", parensPublic1.Text);

        var parensPublic2 = ChatFormatting.ParseMessage("\x01(Alice): hello all");
        Assert.True(parensPublic2.PlaySound);
        Assert.False(parensPublic2.IsTeamChat);

        var specPublic = ChatFormatting.ParseMessage("\x01^0(SPEC) ^3Alice^7: nice shot");
        Assert.True(specPublic.PlaySound);
        Assert.False(specPublic.IsTeamChat);

        // Silent chat mask (\x03): chat line without beep.
        var silent = ChatFormatting.ParseMessage("\x03Server notice");
        Assert.False(silent.PlaySound);
        Assert.False(silent.IsTeamChat);
        Assert.True(silent.IsChatMask);
        Assert.Equal("Server notice", silent.Text);

        // Plain print (no prefix): no beep, stripped cleanly.
        var plain = ChatFormatting.ParseMessage("Player joined the game");
        Assert.False(plain.PlaySound);
        Assert.False(plain.IsChatMask);
        Assert.Equal("Player joined the game", plain.Text);
    }

    [Fact]
    public void WrapColorCodedLines_WrapsOnWordsWithContinuationAndPreservesColor()
    {
        // Fixed-width mock font: 10px per visible character.
        static float Measure(string s) => s.Length * 10f;

        // Short line stays single row.
        List<string> shortRows = ChatFormatting.WrapColorCodedLines("^3Hi^7 there", 200f, Measure);
        Assert.Single(shortRows);
        Assert.Equal("^3Hi^7 there", shortRows[0]);

        // Long line wraps at word boundaries with "^3 ... " prefix and carries ^2 green into row 2.
        List<string> wrapped = ChatFormatting.WrapColorCodedLines("^1Red^7: ^2one two three four five", 150f, Measure);
        Assert.True(wrapped.Count >= 2);
        Assert.StartsWith("^1Red^7: ^2", wrapped[0]);
        Assert.StartsWith("^3 ... ^2", wrapped[1]);
        foreach (string row in wrapped)
            Assert.True(Measure(ChatFormatting.StripColorCodes(row)) <= 150f);

        // Unbreakable long token still makes progress and stays bounded.
        List<string> longWord = ChatFormatting.WrapColorCodedLines("abcdefghijklmnopqrstuvwxyz", 80f, Measure);
        Assert.True(longWord.Count >= 3);
    }

    [Fact]
    public void BuildPromptPreview_AppliesLiveColorsAndRevealsTagAtCaret()
    {
        // Caret at end of "^1hello ^x0f8world": both color tags collapse and color subsequent text.
        string input = "^1hello ^x0f8world";
        List<ChatInputSegment> atEnd = ChatFormatting.BuildPromptPreview(input, input.Length, out int endCaret);
        Assert.Equal(2, atEnd.Count);
        Assert.Equal(new ChatInputSegment("hello ", "^1", IsRevealedTag: false), atEnd[0]);
        Assert.Equal(new ChatInputSegment("world", "^x0f8", IsRevealedTag: false), atEnd[1]);
        Assert.Equal("hello world".Length, endCaret);

        // Caret touching ^1 (index 0, 1, or 2): "^1" is revealed in raw form and caret sits inside/adjacent to it.
        List<ChatInputSegment> touchingFirst = ChatFormatting.BuildPromptPreview(input, 2, out int firstCaret);
        Assert.Equal(3, touchingFirst.Count);
        Assert.Equal(new ChatInputSegment("^1", "^1", IsRevealedTag: true), touchingFirst[0]);
        Assert.Equal(new ChatInputSegment("hello ", "^1", IsRevealedTag: false), touchingFirst[1]);
        Assert.Equal(new ChatInputSegment("world", "^x0f8", IsRevealedTag: false), touchingFirst[2]);
        Assert.Equal(2, firstCaret);

        // Caret inside ^x0f8 (index 10 -> "^x|0f8"): first tag stays collapsed while hex tag reveals raw.
        List<ChatInputSegment> insideHex = ChatFormatting.BuildPromptPreview(input, 10, out int hexCaret);
        Assert.Equal(3, insideHex.Count);
        Assert.Equal(new ChatInputSegment("hello ", "^1", IsRevealedTag: false), insideHex[0]);
        Assert.Equal(new ChatInputSegment("^x0f8", "^x0f8", IsRevealedTag: true), insideHex[1]);
        Assert.Equal(new ChatInputSegment("world", "^x0f8", IsRevealedTag: false), insideHex[2]);
        Assert.Equal("hello ".Length + 2, hexCaret);

        // Escaped caret "^^" collapses to literal "^" away from caret and reveals "^^" when caret touches it.
        List<ChatInputSegment> escapedAway = ChatFormatting.BuildPromptPreview("a^^b", 4, out int escEnd);
        Assert.Single(escapedAway);
        Assert.Equal("a^b", escapedAway[0].Text);
        Assert.Equal(3, escEnd);

        List<ChatInputSegment> escapedNear = ChatFormatting.BuildPromptPreview("a^^b", 2, out int escMid);
        Assert.Equal(3, escapedNear.Count);
        Assert.Equal(new ChatInputSegment("^^", "", IsRevealedTag: true), escapedNear[1]);
        Assert.Equal(2, escMid);
    }

    // -------------------------------------------------------------------------------------- ChatLineEditor

    [Fact]
    public void LineEditor_SupportsCaretMovementWordEditingAndDeletion()
    {
        var ed = new ChatLineEditor();
        ed.Reset("hello world");
        Assert.Equal(11, ed.Caret);

        ed.MoveLeft(byWord: true);
        Assert.Equal(6, ed.Caret); // before "world"

        ed.Insert("brave ");
        Assert.Equal("hello brave world", ed.Text);
        Assert.Equal(12, ed.Caret);

        ed.Home();
        Assert.Equal(0, ed.Caret);
        ed.Delete();
        Assert.Equal("ello brave world", ed.Text);

        ed.End();
        Assert.Equal(ed.Text.Length, ed.Caret);
        ed.DeleteWordBack();
        Assert.Equal("ello brave ", ed.Text);

        ed.MoveLeft();
        ed.ClearToStart();
        Assert.Equal(" ", ed.Text);
        Assert.Equal(0, ed.Caret);

        ed.Insert("abc def");
        ed.MoveLeft(byWord: true);
        ed.ClearToEnd();
        Assert.Equal("abc ", ed.Text);
    }

    [Fact]
    public void LineEditor_HistoryPreservesDraftAndStepsBidirectionally()
    {
        var ed = new ChatLineEditor();
        ed.CommitHistory("first message");
        ed.CommitHistory("second message");

        ed.Reset("unsent draft");
        Assert.True(ed.HistoryPrev());
        Assert.Equal("second message", ed.Text);
        Assert.True(ed.HistoryPrev());
        Assert.Equal("first message", ed.Text);
        Assert.False(ed.HistoryPrev()); // clamped at oldest

        Assert.True(ed.HistoryNext());
        Assert.Equal("second message", ed.Text);
        Assert.True(ed.HistoryNext());
        Assert.Equal("unsent draft", ed.Text); // live draft restored
        Assert.False(ed.HistoryNext());
    }

    [Fact]
    public void LineEditor_TabCompleteMatchesDecolorizedNamesAndCycles()
    {
        var ed = new ChatLineEditor();
        var players = new[] { "^1AlphaWolf", "^4Albatross", "^2Zeus" };

        // Start of line appends ": " and cycles alphabetically.
        ed.Reset("al");
        Assert.True(ed.TabComplete(players));
        Assert.Equal("Albatross: ", ed.Text);
        Assert.True(ed.TabComplete(players));
        Assert.Equal("AlphaWolf: ", ed.Text);
        Assert.True(ed.TabComplete(players));
        Assert.Equal("Albatross: ", ed.Text);

        // Mid-line appends " " instead of ": ".
        ed.Reset("nice shot ze");
        Assert.True(ed.TabComplete(players));
        Assert.Equal("nice shot Zeus ", ed.Text);
    }
}
