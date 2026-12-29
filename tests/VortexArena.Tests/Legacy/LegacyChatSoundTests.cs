using VortexArena.Engine.Simulation;
using VortexArena.Legacy;
using Xunit;

namespace VortexArena.Tests.Legacy;

public class LegacyChatSoundTests
{
    private const string Chime = "misc/mention.wav";

    // A session as CsqcEngineCvars sets it up, and the player's own settings.
    private static (CvarService Session, CvarService Player) Stores(params (string Name, string Value)[] session)
    {
        var s = new CvarService();
        s.Register("con_chatsound", "1");
        s.Register("con_chatsound_file", "sound/misc/talk.wav");
        s.Register("con_chatsound_team_file", "sound/misc/talk2.wav");
        s.Register("con_chatsound_team_mask", "40");
        foreach ((string name, string value) in session) s.Set(name, value);
        var p = new CvarService();
        p.Register("con_chatsound", "1");
        p.Register("con_chatsound_mention", "1");
        p.Register("con_chatsound_mention_file", "");
        return (s, p);
    }

    private static string? Pick((CvarService Session, CvarService Player) stores, string line, bool mentioned = false, bool exists = true) =>
        LegacyChatSound.Pick(stores.Session, stores.Player, line, mentioned, Chime, _ => exists);

    [Theory]
    [InlineData("\u0001^7Alice^7: hi", "misc/talk.wav")]
    [InlineData("\u0002^7Alice^7: hi", "misc/talk.wav")]
    [InlineData("\u0001^3(1)Player^7: hi", "misc/talk.wav")]         // public say with parenthesized name prefix
    [InlineData("\u0001(Alice): hi", "misc/talk.wav")]               // public say with colon after ')'
    [InlineData("\u0001^0(SPEC) ^3Alice^7: hi", "misc/talk.wav")]    // public spectator say with "(SPEC) Name: msg"
    [InlineData("\u0001^7(clan) Bob^7: gg", "misc/talk.wav")]        // public say with clan tag in parens
    [InlineData("\u0002(Alice) hi", "misc/talk.wav")]                // \x02 global chat does not trigger team mask
    [InlineData("\u0001\r^4(^7Alice^4) ^7hi", "misc/talk2.wav")]     // Xonotic's say_team and tell
    [InlineData("\u0001\r* Alice: hi", "misc/talk2.wav")]            // Xonotic tell with \x01\r
    [InlineData("\u0001(Alice) hi", "misc/talk2.wav")]               // classic DP team-chat format without \r
    [InlineData("\u0001^4(^7Cara^4) ^7on left", "misc/talk2.wav")]   // colored classic DP team-chat format
    [InlineData("\u0003a line for the chat area only", null)]
    [InlineData("Alice connected", null)]
    [InlineData("", null)]
    public void TheMarkerChoosesTheSound(string line, string? sample) => Assert.Equal(sample, Pick(Stores(), line));

    [Fact]
    public void AMentionPlaysTheChimeInsteadOfTheBeep()
    {
        var stores = Stores();
        Assert.Equal(Chime, Pick(stores, "\u0001Alice: @me", mentioned: true));
        Assert.Equal(Chime, Pick(stores, "\u0001\r(Alice) @me", mentioned: true));
        Assert.Null(Pick(stores, "\u0003Alice: @me", mentioned: true));

        stores.Player.Set("con_chatsound_mention_file", "sound/misc/own.ogg");
        Assert.Equal("misc/own.ogg", Pick(stores, "\u0001Alice: @me", mentioned: true));
    }

    [Fact]
    public void WithTheChimeOffAMentionBeepsLikeAnyLine()
    {
        var stores = Stores();
        stores.Player.Set("con_chatsound_mention", "0");
        Assert.Equal("misc/talk.wav", Pick(stores, "\u0001Alice: @me", mentioned: true));
        Assert.Equal("misc/talk2.wav", Pick(stores, "\u0001\r(Alice) @me", mentioned: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChatSoundOffSilencesEverything(bool inSession)
    {
        var stores = Stores();
        (inSession ? stores.Session : stores.Player).Set("con_chatsound", "0");
        Assert.Null(Pick(stores, "\u0001Alice: hi"));
        Assert.Null(Pick(stores, "\u0001\r(Alice) hi"));
        Assert.Null(Pick(stores, "\u0001Alice: @me", mentioned: true));
    }

    [Fact]
    public void AnEmptyFileIsSilence()
    {
        var stores = Stores(("con_chatsound_file", ""));
        Assert.Null(Pick(stores, "\u0001Alice: hi"));
        Assert.Equal("misc/talk2.wav", Pick(stores, "\u0001\r(Alice) hi"));
    }

    [Fact]
    public void TeamChatWithoutATeamSoundPlaysTheNormalOne()
    {
        Assert.Equal("misc/talk.wav", Pick(Stores(("con_chatsound_team_file", "")), "\u0001\r(Alice) hi"));
        Assert.Equal("misc/talk.wav", Pick(Stores(), "\u0001\r(Alice) hi", exists: false));
    }

    [Fact]
    public void TheTeamMaskIsTheSessions()
    {
        var stores = Stores(("con_chatsound_team_mask", "91"));   // '['
        Assert.Equal("misc/talk2.wav", Pick(stores, "\u0001[Alice] hi"));
        Assert.Equal("misc/talk.wav", Pick(stores, "\u0001(Alice) hi"));
    }

    [Fact]
    public void WithoutAnyStoreTheEngineDefaultsApply() =>
        Assert.Equal("misc/talk.wav", LegacyChatSound.Pick(null, null, "\u0001Alice: hi", false, Chime, _ => true));

    [Fact]
    public void FallsBackToPlayerTeamMaskWhenSessionOmitsIt()
    {
        var session = new CvarService();
        session.Register("con_chatsound", "1");
        session.Register("con_chatsound_file", "sound/misc/talk.wav");
        session.Register("con_chatsound_team_file", "sound/misc/talk2.wav");
        var player = new CvarService();
        player.Register("con_chatsound", "1");
        player.Register("con_chatsound_team_mask", "91"); // '['

        Assert.Equal("misc/talk2.wav", LegacyChatSound.Pick(session, player, "\u0001[Alice] hi", false, Chime, _ => true));
        Assert.Equal("misc/talk.wav", LegacyChatSound.Pick(session, player, "\u0001(Alice) hi", false, Chime, _ => true));
    }
}
