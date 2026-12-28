using VortexArena.Common.Menu;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The player on the profile page during a match: when they are drawn, and that their studio is their own.</summary>
public class HeroPreviewTests
{
    private static int Pictures(HeroPreviewPolicy p, float fps, float seconds, bool turning = false)
    {
        int n = 0;
        for (int i = 0; i < (int)MathF.Round(fps * seconds); i++)
            if (p.Advance(1f / fps, turning, out _)) n++;
        return n;
    }

    private static HeroPreviewPolicy OnScreen()
    {
        var p = new HeroPreviewPolicy();
        p.Show(true);
        Assert.True(p.Advance(0f, false, out _));       // the first picture comes at once
        return p;
    }

    [Fact]
    public void NothingIsDrawnBeforeItIsShown()
    {
        var p = new HeroPreviewPolicy();
        p.Changed();
        Assert.False(p.Shown);
        Assert.Equal(0, Pictures(p, 60f, 2f, turning: true));
    }

    [Theory]
    [InlineData(30f)]
    [InlineData(60f)]
    [InlineData(144f)]
    [InlineData(240f)]
    [InlineData(500f)]
    public void AStandingPlayerIsDrawnThirtyTimesASecond(float fps) => Assert.InRange(Pictures(OnScreen(), fps, 4f), 118, 124);

    [Fact]
    public void ASlowGameIsNotAskedForMoreThanItsFrames() => Assert.Equal(40, Pictures(OnScreen(), 20f, 2f));

    [Fact]
    public void TurningIsDrawnEveryFrame() => Assert.Equal(144, Pictures(OnScreen(), 144f, 1f, turning: true));

    [Fact]
    public void AChangeIsDrawnInTheNextFrameAndOnce()
    {
        HeroPreviewPolicy p = OnScreen();
        Assert.False(p.Advance(0.001f, false, out _));
        p.Changed();
        Assert.True(p.Advance(0.001f, false, out _));
        Assert.False(p.Advance(0.001f, false, out _));
    }

    [Fact]
    public void HidingStopsItInTheSameFrame()
    {
        HeroPreviewPolicy p = OnScreen();
        p.Changed();
        Assert.True(p.Show(false));
        Assert.False(p.Show(false));                    // no news
        Assert.Equal(0, Pictures(p, 60f, 5f, turning: true));
        Assert.True(p.Show(true));
        // The time it was away is not caught up with.
        Assert.True(p.Advance(1f / 60f, false, out float step));
        Assert.Equal(1f / 60f, step, 4);
    }

    [Theory]
    [InlineData(60f)]
    [InlineData(144f)]
    public void ThePlayerMovesAtTheSpeedOfTheClock(float fps)
    {
        HeroPreviewPolicy p = OnScreen();
        float moved = 0f;
        for (int i = 0; i < (int)(fps * 3f); i++)
            if (p.Advance(1f / fps, false, out float step)) moved += step;
        Assert.InRange(moved, 2.95f, 3.001f);
    }

    [Fact]
    public void AHitchDoesNotThrowThePlayerAhead()
    {
        HeroPreviewPolicy p = OnScreen();
        Assert.True(p.Advance(2f, false, out float step));
        Assert.Equal(0.1f, step, 4);
        Assert.InRange(Pictures(p, 60f, 1f), 29, 32);   // and causes no burst of pictures afterwards
    }

    [Theory]
    [InlineData(0.35f)]
    [InlineData(0.8f)]
    [InlineData(1f)]
    [InlineData(1.8f)]
    public void TheWholePlayerIsInThePicture(float aspect)
    {
        (float span, float middle) = HeroPreviewFrame.For(aspect);
        float bottom = middle - span * 0.5f, top = middle + span * 0.5f;
        Assert.True(HeroPreviewFrame.Feet > bottom + span * 0.15f, "the feet stand above the buttons");
        Assert.True(HeroPreviewFrame.Head + 24f < top, "a jump stays in the picture");
        Assert.True(span * aspect >= 2f * HeroPreviewFrame.Reach - 0.01f, "weapon and elbows fit the width");
    }

    // The studio itself needs the engine, so what must hold for it is read from its source.
    private static string Source(string file) => File.ReadAllText(Path.Combine(TestPaths.RepoRoot, file));

    [Fact]
    public void TheStudioIsAWorldOfItsOwnAndDrawsOnlyWhenAsked()
    {
        string s = Source("game/menu/vortex/HeroPreview.cs");
        Assert.Contains("OwnWorld3D = true", s);
        Assert.Contains("RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled,", s);        // as it is made
        Assert.Contains("if (!on) _view.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;", s);
        Assert.Contains("SubViewport.UpdateMode.Once;", s);
        Assert.DoesNotContain("UpdateMode.Always", s);
        Assert.DoesNotContain("UpdateMode.WhenVisible", s);
        // Settings that the match draws with are not touched.
        Assert.DoesNotContain("RenderingServer.", s);
        Assert.DoesNotContain("ShadowEnabled = true", s);
    }

    [Fact]
    public void ItsFrameIsMeasured()
    {
        Assert.Contains("Prof.Sample(\"heropreview\")", Source("game/menu/vortex/HeroPreview.cs"));
        Assert.Contains("\"heropreview\"", Source("game/client/FrameProfiler.cs"));
    }

    [Fact]
    public void TheMenuKeepsOneForTheMatchAndTheForgeEmptiesIt()
    {
        string s = Source("game/menu/vortex/VortexMenu.cs");
        Assert.Contains("if (Stage is not null || !InMatch", s);
        Assert.Contains("if (Preview is null) AddChild(_preview = new HeroPreview());", s);
        Assert.Contains("if (_page is ForgePage) Preview?.Clear();", s);
    }
}
