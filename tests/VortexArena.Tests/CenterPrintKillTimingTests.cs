using VortexArena.Common.Gameplay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>[T76] MSG_CENTER_KILL timing, live and backdated by a replay seek's silent rebuild.</summary>
public class CenterPrintKillTimingTests
{
    [Fact]
    public void Live_Kill_Fades_From_Now_And_Is_Never_Dropped_Outright()
    {
        var t = CenterPrintKillTiming.Compute(now: 100, fadeOut: 0.15);
        Assert.Equal(0.15, t.Fade, 6);
        Assert.Equal(100.15, t.ExpireTime, 6);
        Assert.Equal(99.85, t.StartTime, 6);
        Assert.False(t.Gone);
        Assert.False(CenterPrintKillTiming.Compute(100, 0).Gone);   // fade 0: the panel reaps it, as before
    }

    [Fact]
    public void Rebuilt_Kill_Seconds_Before_The_Target_Is_Already_Gone()
    {
        // Reviewer scenario: countdown pushed at T-4 s, killed at T-3 s, then demo_seek T. Linear playback shows
        // nothing at T, so the rebuild must drop the line instead of re-fading it.
        var t = CenterPrintKillTiming.Compute(now: 50, fadeOut: 0.15, ageSeconds: 3);
        Assert.True(t.Gone);
        Assert.Equal(47.15, t.ExpireTime, 6);
    }

    [Fact]
    public void Rebuilt_Kill_Inside_The_Fade_Keeps_Only_The_Remaining_Fade()
    {
        var t = CenterPrintKillTiming.Compute(now: 50, fadeOut: 1.0, ageSeconds: 0.4);
        Assert.False(t.Gone);
        Assert.Equal(50.6, t.ExpireTime, 6);   // 0.6 s of fade left, as linear playback would show
        Assert.Equal(48.6, t.StartTime, 6);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(-1.0)]
    [InlineData(double.PositiveInfinity)]
    public void Bad_Inputs_Fall_Back_To_A_Live_Kill(double bad)
    {
        var t = CenterPrintKillTiming.Compute(now: 10, fadeOut: bad, ageSeconds: bad);
        Assert.False(t.Gone);
        Assert.True(double.IsFinite(t.ExpireTime));
        Assert.Equal(5.0, CenterPrintKillTiming.Compute(10, 99).Fade);   // QC min(5, fade_out)
    }
}
