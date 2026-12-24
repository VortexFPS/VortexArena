using VortexArena.Common.Gameplay.Scoring;
using Xunit;

namespace VortexArena.Tests;

/// <summary>How the Vortex scoreboard makes players and columns fit (ScoreboardFit).</summary>
public class ScoreboardFitTests
{
    [Fact]
    public void ColumnsLeaveInOrderOfImportance()
    {
        bool[] keep = new bool[4];
        // Damage, deaths, ping, score: score matters most, damage least.
        float used = ScoreboardFit.KeepColumns([80f, 50f, 50f, 70f], [30, 4, 2, 0], 180f, keep);
        Assert.Equal(new[] { false, true, true, true }, keep);
        Assert.Equal(170f, used);
    }

    [Fact]
    public void EveryColumnStaysWhenThereIsRoom()
    {
        bool[] keep = new bool[3];
        ScoreboardFit.KeepColumns([80f, 50f, 50f], [30, 4, 2], 180f, keep);
        Assert.All(keep, Assert.True);
    }

    [Theory]
    [InlineData(2, 1150f, 2)]
    [InlineData(2, 700f, 1)]
    [InlineData(1, 3000f, 1)]
    [InlineData(4, 1150f, 2)]
    public void TablesStandSideBySideWhenWide(int tables, float width, int expected) =>
        Assert.Equal(expected, ScoreboardFit.Across(tables, width, 420f));

    [Fact]
    public void RowsShrinkBeforeAnyIsLeftOut()
    {
        Assert.Equal((36f, int.MaxValue), ScoreboardFit.Rows([4, 4], 2, 400f, 22f, 36f));
        Assert.Equal((25f, int.MaxValue), ScoreboardFit.Rows([16, 16], 2, 400f, 22f, 36f));
        Assert.Equal((22f, 18), ScoreboardFit.Rows([32], 1, 400f, 22f, 36f));
    }

    [Theory]
    [InlineData(290f, 10, 29f)] // crowded but fits
    [InlineData(290f, 5, 36f)]  // already clear
    [InlineData(210f, 10, 36f)] // keep the readable roster
    [InlineData(100f, 0, 36f)]
    public void QuickLookKeepsRoomAboveAimWhenPossible(float space, int lines, float height) =>
        Assert.Equal(height, ScoreboardFit.AboveAim(36f, 22f, space, lines));

    [Fact]
    public void UnevenTablesAreCappedTogether()
    {
        // Two bands of two teams: the short ones keep all their players.
        (float h, int max) = ScoreboardFit.Rows([10, 10, 2, 2], 2, 220f, 22f, 36f);
        Assert.Equal(22f, h);
        Assert.Equal(8, max);
    }

    [Theory]
    [InlineData(8, 10, 5, 0, 8)]      // fits
    [InlineData(20, 10, -1, 0, 9)]    // the top, one line for "11 more"
    [InlineData(20, 10, 4, 0, 9)]     // already in view
    [InlineData(20, 10, 12, 4, 9)]    // moved to show row 13
    [InlineData(20, 10, 19, 11, 9)]   // the end
    public void LongListsFollowTheFocus(int count, int slots, int focus, int first, int shown) =>
        Assert.Equal((first, shown), ScoreboardFit.Window(count, slots, focus));
}
