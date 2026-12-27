using VortexArena.Common.Gameplay;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using Xunit;

namespace VortexArena.Tests;

[Collection("GlobalState")]
public sealed class PlayerNamePolicyTests
{
    [Theory]
    [InlineData("Player", "Player", 6)]
    [InlineData("^1Vortex^7Hero", "VortexHero", 10)]
    [InlineData("^xF80Ace^7_99", "Ace_99", 5)]
    [InlineData("[BOT] Airhead", "[BOT] Airhead", 10)]
    [InlineData("René", "René", 4)]
    [InlineData("abc", "abc", 3)]
    public void Validate_AcceptsReadableNames_WithOrWithoutColorCodes(string raw, string expectedPlain, int expectedReadable)
    {
        PlayerNameValidationResult res = PlayerNamePolicy.Validate(raw);
        Assert.True(res.IsValid, res.ErrorReason);
        Assert.Equal(expectedPlain, res.VisiblePlainText);
        Assert.Equal(expectedReadable, res.ReadableCount);
        Assert.False(res.HadDisallowedChars);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    [InlineData("ab")]
    [InlineData("^1a^2b")]
    [InlineData("^xF00^7")]
    [InlineData("---")]
    [InlineData("...")]
    [InlineData("[  ]")]
    public void Validate_RejectsEmptyColorOnlyPunctuationOrTooShortNames(string raw)
    {
        PlayerNameValidationResult res = PlayerNamePolicy.Validate(raw);
        Assert.False(res.IsValid);
        Assert.NotNull(res.ErrorReason);
        Assert.True(res.ReadableCount < PlayerNamePolicy.MinReadableLength);
    }

    [Theory]
    [InlineData("🔥😎💀")]
    [InlineData("😭⚡❇❈")]
    [InlineData("★☆♥")]
    [InlineData("Alice🔥")]
    [InlineData("\uE001\uE002\uE003")]              // Quake/Xonotic private-use icon glyphs
    [InlineData("Z\u0301\u0302\u0303algo")]          // Zalgo combining marks
    [InlineData("Inv\u200Bisi\u200Dble")]            // Zero-width space / ZWJ
    [InlineData("Line\nBreak")]                      // Control character
    public void Validate_RejectsEmojisPrivateUseCombiningAndControlChars(string raw)
    {
        PlayerNameValidationResult res = PlayerNamePolicy.Validate(raw);
        Assert.False(res.IsValid);
        Assert.True(res.HadDisallowedChars);
        Assert.NotNull(res.ErrorReason);
    }

    [Fact]
    public void EnsureValid_SanitizesMixedEmojiNamesAndFallsBackOnGarbage()
    {
        Assert.Equal("Alice", PlayerNamePolicy.EnsureValid("🔥Alice😎"));
        Assert.Equal("^1Alice", PlayerNamePolicy.EnsureValid("^1🔥Alice⚡"));
        Assert.Equal("Player", PlayerNamePolicy.EnsureValid("🔥😎💀"));
        Assert.Equal("Player", PlayerNamePolicy.EnsureValid("^1a"));
        Assert.Equal("Player7", PlayerNamePolicy.EnsureValid("😭⚡", fallback: "Player7"));
    }

    [Fact]
    public void ServerCmdName_RejectsInvalidAndEmojiNames_KeepingPreviousValidName()
    {
        var world = new GameWorld(new CollisionWorld());
        world.Boot();
        Player p = world.Clients.ClientConnect(isBot: false, netName: "ValidName").Player;

        CommandContext badEmoji = world.Commands.Execute("name 🔥😎💀", isServerConsole: false, caller: p);
        Assert.Contains("rejected", badEmoji.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ValidName", p.NetName);

        CommandContext tooShort = world.Commands.Execute("name ^1ab", isServerConsole: false, caller: p);
        Assert.Contains("rejected", tooShort.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ValidName", p.NetName);

        CommandContext good = world.Commands.Execute("name ^2ArenaHero", isServerConsole: false, caller: p);
        Assert.Equal("^2ArenaHero", p.NetName);
    }

    [Fact]
    public void ClientConnect_SanitizesInvalidHumanNames_WhilePreservingBotsAndValidDefaults()
    {
        var world = new GameWorld(new CollisionWorld());
        world.Boot();

        Player emojiOnly = world.Clients.ClientConnect(isBot: false, netName: "🔥💀").Player;
        Assert.Equal("Player", emojiOnly.NetName);

        Player mixed = world.Clients.ClientConnect(isBot: false, netName: "⚡Vortex🔥").Player;
        Assert.Equal("Vortex", mixed.NetName);

        Player bot = world.Clients.ClientConnect(isBot: true, netName: "[BOT] Airhead").Player;
        Assert.Equal("[BOT] Airhead", bot.NetName);
    }
}
