using System.Linq;
using VortexArena.Common.Gameplay;
using Xunit;

namespace VortexArena.Tests;

public class SimpleItemsTests
{
    [Fact]
    public void ThePlayersSetComesFirstThenTheOriginalOne()
    {
        string[] tried = SimpleItems.Candidates("models/items/g_h25.md3", "_luma").ToArray();
        Assert.Equal("models/items/g_h25_luma.iqm", tried[0]);
        Assert.Equal("models/items/g_h25_luma.md3", tried[2]);
        Assert.Equal("models/items/g_h25_simple.iqm", tried[4]);
        Assert.Equal(8, tried.Length);
    }

    [Theory]
    [InlineData("_simple")]
    [InlineData("")]
    [InlineData(null)]
    public void WithoutAnotherSetOnlyTheOriginalIsTried(string? postfix) =>
        Assert.Equal(4, SimpleItems.Candidates("models/items/g_h25.md3", postfix).Count());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*12")]
    [InlineData("models/v1.2/thing")]
    public void AModelThatIsNoFileHasNoIcon(string? model) => Assert.Empty(SimpleItems.Candidates(model, "_luma"));
}
