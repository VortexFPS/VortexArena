using VortexArena.Common.Config;
using Xunit;

namespace VortexArena.Tests;

public sealed class RenderScalePolicyTests
{
    [Theory]
    [InlineData(1.0f)]
    [InlineData(1.5f)]
    [InlineData(0f)]
    [InlineData(-0.5f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void NativeOrInvalidScale_BypassesUpscalersAndKeepsMsaa(float rawScale)
    {
        RenderScaleSettings s = RenderScalePolicy.Resolve(rawScale, rawUpscaler: 2f, supportsFsr: true);

        Assert.Equal(1.0f, s.Scale);
        Assert.Equal(RenderUpscalerMode.Bilinear, s.Mode);
        Assert.False(s.DisableMsaa);
    }

    [Fact]
    public void SubNativeScale_ClampsLowerBoundToHalf()
    {
        RenderScaleSettings s = RenderScalePolicy.Resolve(0.1f, rawUpscaler: 1f, supportsFsr: true);

        Assert.Equal(0.5f, s.Scale);
        Assert.Equal(RenderUpscalerMode.Fsr, s.Mode);
        Assert.False(s.DisableMsaa);
    }

    [Theory]
    [InlineData(0f, RenderUpscalerMode.Bilinear, false)]
    [InlineData(1f, RenderUpscalerMode.Fsr, false)]
    [InlineData(2f, RenderUpscalerMode.Fsr2, true)]
    [InlineData(99f, RenderUpscalerMode.Bilinear, false)]
    [InlineData(-1f, RenderUpscalerMode.Bilinear, false)]
    [InlineData(float.NaN, RenderUpscalerMode.Bilinear, false)]
    public void ForwardPlusUpscalerModes_ResolveAndToggleMsaaForFsr2Only(
        float rawUpscaler,
        RenderUpscalerMode expectedMode,
        bool expectedDisableMsaa)
    {
        RenderScaleSettings s = RenderScalePolicy.Resolve(0.67f, rawUpscaler, supportsFsr: true);

        Assert.Equal(0.67f, s.Scale);
        Assert.Equal(expectedMode, s.Mode);
        Assert.Equal(expectedDisableMsaa, s.DisableMsaa);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1f)]
    [InlineData(2f)]
    public void NonForwardPlusRenderer_AlwaysFallsBackToBilinearAndKeepsMsaa(float rawUpscaler)
    {
        RenderScaleSettings s = RenderScalePolicy.Resolve(0.67f, rawUpscaler, supportsFsr: false);

        Assert.Equal(0.67f, s.Scale);
        Assert.Equal(RenderUpscalerMode.Bilinear, s.Mode);
        Assert.False(s.DisableMsaa);
    }
}
