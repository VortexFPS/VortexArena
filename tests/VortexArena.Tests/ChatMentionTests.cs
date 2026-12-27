using System.Collections.Generic;
using System.Linq;
using VortexArena.Engine.Console;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Referring to a player as <c>@name</c> in chat: the query, the list, the insertion and the finished line.</summary>
public class ChatMentionTests
{
    private static readonly string[] Players = { "^1Al^7ice", "Bob", "^x0f8Malcolm", "Al", "Al Pacino", "[TAG] ^3Zed", "alan" };

    private static string[] Rank(string query, string? exclude = null) =>
        ChatMentions.Rank(query, Players, exclude).Select(c => c.CleanName).ToArray();

    // ---- the query at the caret

    [Theory]
    [InlineData("@", 1, 0, "")]
    [InlineData("@al", 3, 0, "al")]
    [InlineData("@alice", 3, 0, "al")]          // only up to the caret
    [InlineData("hello @al", 9, 6, "al")]
    [InlineData("a\t@b", 4, 2, "b")]
    [InlineData("@bob and @a", 11, 9, "a")]
    public void Query_IsFoundAtTheCaret(string text, int caret, int start, string query)
    {
        Assert.True(ChatMentions.TryGetQuery(text, caret, out int s, out string q));
        Assert.Equal((start, query), (s, q));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("al", 2)]
    [InlineData("me@home", 7)]                  // inside a word
    [InlineData("@al ", 4)]                     // finished
    [InlineData("@al", 0)]                      // the caret is in front of it
    [InlineData("hi @al there", 12)]
    public void Query_IsAbsent(string? text, int caret) => Assert.False(ChatMentions.TryGetQuery(text, caret, out _, out _));

    [Fact]
    public void Query_CaretOutsideTheTextIsHarmless()
    {
        Assert.True(ChatMentions.TryGetQuery("@al", 99, out _, out string q));
        Assert.Equal("al", q);
        Assert.False(ChatMentions.TryGetQuery("@al", -5, out _, out _));
    }

    // ---- who it could be

    [Fact]
    public void Rank_PrefixBeforeSubstring_WithoutColorsOrCase() =>
        Assert.Equal(new[] { "Al", "Al Pacino", "alan", "Alice", "Malcolm" }, Rank("AL"));

    [Fact]
    public void Rank_EmptyQueryIsEverybodyButTheOneWhoTypes()
    {
        string[] all = Rank("", exclude: "^5bob");
        Assert.Equal(Players.Length - 1, all.Length);
        Assert.DoesNotContain("Bob", all);
    }

    [Fact]
    public void Rank_KeepsTheColoredName() => Assert.Equal("^1Al^7ice", ChatMentions.Rank("alic", Players).Single().RawName);

    [Fact]
    public void Rank_DropsEmptyAndDoubledNames() =>
        Assert.Single(ChatMentions.Rank("", new[] { "", "^1", "  ", "Bob", "^2bob" }));

    [Fact]
    public void Rank_NothingFits()
    {
        Assert.Empty(Rank("xyz"));
        Assert.Empty(ChatMentions.Rank("a", null));
    }

    [Fact]
    public void Rank_FindsNamesInQuakeLettersAndDecoratedUnicode()
    {
        string quake = string.Concat("Hero".Select(c => (char)(0xE080 + c)));
        Assert.Equal(quake, ChatMentions.Rank("her", new[] { quake }).Single().CleanName);
        Assert.Empty(ChatMentions.Rank("neo", new[] { "\uD835" }));                               // half a character
    }

    [Theory]
    [InlineData("Jos\u00E9", "Jose")]
    [InlineData("Jose\u0301", "Jose")]                                        // the accent as a character of its own
    [InlineData("\u00C0\u00DF\u00E0\u00FF\u0100\u0131\u0142\u017E\u017F", "AsayAilzs")]
    [InlineData("\U0001D40D\U0001D41E\U0001D428\U0001D7CF", "Neo1")]          // mathematical bold
    [InlineData("\u24C3\u24D4\u24DE", "Neo")]                                 // in circles
    [InlineData("\uFF2E\uFF45\uFF4F", "Neo")]                                 // full width
    [InlineData("\uE012\uE01B\uE0C1", "09A")]                                 // Quake's golden digits, a red letter
    [InlineData("\u0418\u0432\u0430\u043D", "\u0418\u0432\u0430\u043D")]      // another alphabet stays
    public void Plain_IsWhatIsTyped(string name, string plain) => Assert.Equal(plain, ChatMentions.Plain(name));

    // ---- putting it into the line

    private static ChatLineEditor Editor(string text, int back = 0)
    {
        var e = new ChatLineEditor();
        e.Reset(text);
        for (int i = 0; i < back; i++) e.MoveLeft(false);
        return e;
    }

    [Theory]
    [InlineData("@al", 0, "@Alice ", 7)]
    [InlineData("hi @al", 0, "hi @Alice ", 10)]
    [InlineData("@al hello", 6, "@Alice hello", 7)]       // the space that is there is used
    [InlineData("@alxyz hello", 9, "@Alice hello", 7)]    // the caret inside the word: all of it goes
    public void Select_ReplacesTheQuery(string text, int back, string expected, int caret)
    {
        ChatLineEditor e = Editor(text, back);
        Assert.True(e.SelectMentionCandidate(ChatMentions.Rank("alic", Players), 0));
        Assert.Equal((expected, caret), (e.Text, e.Caret));
    }

    [Fact]
    public void Select_TabGoesOnToTheNextInPlace()
    {
        ChatLineEditor e = Editor("yo @al");
        Assert.True(e.SelectMentionCandidate(ChatMentions.Rank("al", Players), 0));
        Assert.Equal("yo @Al ", e.Text);
        Assert.True(e.TabComplete(Players));
        Assert.Equal("yo @Al Pacino ", e.Text);
        Assert.True(e.TabComplete(Players));
        Assert.Equal("yo @alan ", e.Text);
        e.Insert("!");                                      // typing ends the cycle
        Assert.False(e.TabComplete(Players));
        Assert.Equal("yo @alan !", e.Text);
    }

    [Fact]
    public void Select_AtTheStartHasNoColon_AndPlainTabStillHasOne()
    {
        ChatLineEditor e = Editor("@bo");
        e.SelectMentionCandidate(ChatMentions.Rank("bo", Players), 0);
        Assert.Equal("@Bob ", e.Text);
        e = Editor("bo");
        e.TabComplete(Players);
        Assert.Equal("Bob: ", e.Text);
    }

    [Fact]
    public void Select_ChangesNothingWithoutAQueryOrRoom()
    {
        List<ChatMentionCandidate> alice = ChatMentions.Rank("alic", Players);
        ChatLineEditor e = Editor("hello");
        Assert.False(e.SelectMentionCandidate(alice, 0));
        Assert.False(e.SelectMentionCandidate(alice, 5));
        Assert.False(e.SelectMentionCandidate(null, 0));
        Assert.Equal("hello", e.Text);
        var tight = new ChatLineEditor(5);
        tight.Reset("@al");
        Assert.False(tight.SelectMentionCandidate(alice, 0));
        Assert.Equal("@al", tight.Text);
    }

    [Fact]
    public void Select_ACaretInANameCannotBecomeAColor()
    {
        var players = new[] { "a^^1b" };                    // seen as "a^1b"
        ChatLineEditor e = Editor("@a");
        e.SelectMentionCandidate(ChatMentions.Rank("a", players), 0);
        Assert.Equal("@a^^1b ", e.Text);
        Assert.True(ChatMentions.MentionsLocalPlayer(e.Text, players[0], players));
    }

    // ---- the list over the line

    [Fact]
    public void Picker_FollowsTheQuery()
    {
        var p = new ChatMentionPicker();
        p.Update("hi", 2, Players);
        Assert.False(p.IsOpen);
        p.Update("@al", 3, Players, "Al");
        Assert.True(p.IsOpen);
        Assert.Equal("Al Pacino", p.Candidates[p.Selected].CleanName);
        p.Update("@al ", 4, Players);
        Assert.False(p.IsOpen);
    }

    [Fact]
    public void Picker_MovesAroundTheEndsAndShowsSixRows()
    {
        var p = new ChatMentionPicker();
        string[] many = Enumerable.Range(0, 9).Select(i => "p" + i).ToArray();
        p.Update("@", 1, many);
        for (int i = 0; i < 6; i++) p.Move(1);
        Assert.Equal((6, 1), (p.Selected, p.First));
        p.Move(-6);
        Assert.Equal((0, 0), (p.Selected, p.First));
        p.Move(-1);
        Assert.Equal((8, 3), (p.Selected, p.First));
        p.Move(1);
        Assert.Equal((0, 0), (p.Selected, p.First));
    }

    [Fact]
    public void Picker_KeepsThePickWhenThePlayersChange_AndStartsOverWithTheQuery()
    {
        var p = new ChatMentionPicker();
        p.Update("@", 1, new[] { "b", "c" });
        p.Move(1);
        p.Update("@", 1, new[] { "a", "b", "c" });
        Assert.Equal("c", p.Candidates[p.Selected].CleanName);
        p.Update("@", 1, new[] { "a", "b" });               // that player left
        Assert.Equal(0, p.Selected);
        p.Move(1);
        p.Update("@b", 2, new[] { "ab", "b" });
        Assert.Equal("b", p.Candidates[p.Selected].CleanName);
    }

    [Fact]
    public void Picker_DismissedStaysClosedForThatAt()
    {
        var p = new ChatMentionPicker();
        p.Update("@a", 2, Players);
        p.Dismiss();
        p.Update("@al", 3, Players);
        Assert.False(p.IsOpen);
        p.Update("@al @a", 6, Players);                     // another one
        Assert.True(p.IsOpen);
        p.Dismiss();
        p.Update("@al ", 4, Players);
        p.Update("@al @", 5, Players);                      // taken back and typed again
        Assert.True(p.IsOpen);
    }

    [Fact]
    public void Picker_IsCompleteWhenThePickedNameIsTyped()
    {
        var p = new ChatMentionPicker();
        p.Update("@bo", 3, Players);
        Assert.False(p.IsComplete);
        p.Update("@bob", 4, Players);
        Assert.True(p.IsComplete);
        p.Update("@al", 3, Players);
        Assert.True(p.IsComplete);
        p.Move(1);
        Assert.False(p.IsComplete);
    }

    // ---- the finished line

    [Theory]
    [InlineData("@Al", true)]
    [InlineData("@al!", true)]
    [InlineData("hey @AL, look", true)]
    [InlineData("(@al)", true)]
    [InlineData("@^1A^2l", true)]               // colors inside
    [InlineData("@Alice", false)]
    [InlineData("@Al Pacino", false)]           // somebody else's longer name
    [InlineData("@al_x", false)]
    [InlineData("@al2", false)]
    [InlineData("Al", false)]
    [InlineData("me@al", false)]
    [InlineData("@", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void MentionsLocalPlayer_OnlyTheWholeName(string? message, bool expected) =>
        Assert.Equal(expected, ChatMentions.MentionsLocalPlayer(message, "^4Al", Players));

    [Fact]
    public void MentionsLocalPlayer_WithoutARosterOrAName()
    {
        Assert.True(ChatMentions.MentionsLocalPlayer("@bob", "Bob", null));
        Assert.False(ChatMentions.MentionsLocalPlayer("@bob", "", Players));
        Assert.False(ChatMentions.MentionsLocalPlayer("@bob", null, null));
    }

    [Fact]
    public void Find_NamesWithSpacesAndSymbols()
    {
        List<ChatMention> found = ChatMentions.Find("@al pacino and @[TAG] Zed or @tag] zed", "Bob", Players);
        Assert.Equal(new[] { "Al Pacino", "[TAG] Zed", "[TAG] Zed" }, found.Select(m => m.Name));
        Assert.All(found, m => Assert.True(m.Known && !m.Local));
    }

    [Fact]
    public void Find_TheFirstWordIsEnoughWhenOnlyOneFits()
    {
        var players = new[] { "John Smith", "Mary Ann", "Mary Lou" };
        Assert.Equal("John Smith", ChatMentions.Find("@john: hi", null, players).Single().Name);
        Assert.True(ChatMentions.MentionsLocalPlayer("@john", "John Smith", players));
        Assert.False(ChatMentions.Find("@mary", null, players).Single().Known);
        Assert.False(ChatMentions.MentionsLocalPlayer("@joh", "John Smith", players));
    }

    [Fact]
    public void Find_AnUnknownWordIsAMentionOfNobody()
    {
        ChatMention m = ChatMentions.Find("ask @someone.", "Bob", Players).Single();
        Assert.Equal(("someone", false, false), (m.Name, m.Known, m.Local));
        Assert.Equal((4, 12), (m.Start, m.End));
        Assert.Empty(ChatMentions.Find("a @ b @! c", "Bob", Players));
    }

    [Fact]
    public void Color_PutsTheInterruptedColorBack()
    {
        string Colored(string text, string local) => ChatMentions.Color(text, ChatMentions.Find(text, local, Players));
        Assert.Equal($"hi {ChatMentions.OtherColor}@Bob^7!", Colored("hi @Bob!", "Al"));
        Assert.Equal($"^2hi {ChatMentions.LocalColor}@Bob^2 yo", Colored("^2hi @Bob yo", "Bob"));
        Assert.Equal($"{ChatMentions.OtherColor}@Bob^3 yo", Colored("@^1B^3ob yo", "Al"));       // one color, then the last
        Assert.Equal("nobody", Colored("nobody", "Al"));
    }

    [Theory]
    [InlineData("^7Bob^7: hi @Al", true, false)]
    [InlineData("^7Al^7: I am @Al", true, true)]                      // one's own message
    [InlineData("^1(^7Bob^1) ^7@al go", true, false)]                 // team
    [InlineData("\r^1(^7Al^1) ^7@al go", true, true)]
    [InlineData("^4* ^7Al waves at @Al", true, true)]                 // /me
    [InlineData("* ^7Bob^3 tells you: ^7@Al hi", true, false)]
    [InlineData("* ^3You tell ^7Bob: ^7@Al hi", true, true)]
    [InlineData("^7Bob^7: hi @Alice", false, false)]
    [InlineData("^7Bob^7: hi", false, false)]
    public void Read_KnowsWhoWrites(string line, bool mentions, bool own)
    {
        ChatMentionLine read = ChatMentions.Read(line, "Al", Players);
        Assert.Equal(mentions, read.MentionsLocal);
        Assert.Equal(mentions && !own, read.Alerts);
        Assert.Equal(ChatFormatting.StripColorCodes(line), ChatFormatting.StripColorCodes(read.Text));
    }

    [Fact]
    public void Read_ASendersNameIsNoMention()
    {
        var players = new[] { "@Al", "Al" };
        Assert.False(ChatMentions.Read("^7@Al^7: hello", "Al", players).MentionsLocal);
        Assert.True(ChatMentions.Read("^7@Al^7: hello @Al", "Al", new[] { "Al", "@Al" }).Alerts);
        Assert.Equal("", ChatMentions.Read(null, "Al", players).Text);
    }
}
