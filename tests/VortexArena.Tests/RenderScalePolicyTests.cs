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

    [Fact]
    public void RenderScaleOwnership_AndDisplayFramebufferThreadSafety_ContractsHold()
    {
        string repoRoot = TestPaths.RepoRoot;
        string pictureSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "game", "client", "PictureSettings.cs"));
        string scaleSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "game", "client", "GameRenderScale.cs"));
        string fbSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "game", "client", "DisplayFramebuffer.cs"));

        // PictureSettings must never scale the root viewport or stomp on GameRenderScale's MSAA override.
        Assert.DoesNotContain("WorldScale(", pictureSrc, System.StringComparison.Ordinal);
        Assert.DoesNotContain("\"r_viewscale\"", pictureSrc, System.StringComparison.Ordinal);
        Assert.Contains("if (!GameRenderScale.IsActive)", pictureSrc, System.StringComparison.Ordinal);

        // GameRenderScale listens to live vid_samples and caches SupportsFsr.
        Assert.Contains("\"vid_samples\"", scaleSrc, System.StringComparison.Ordinal);
        Assert.Contains("s_supportsFsr ??=", scaleSrc, System.StringComparison.Ordinal);

        // DisplayFramebuffer publishes Active+NeedsInverse atomically via Volatile before off-thread PreEncode reads it.
        Assert.Contains("Volatile.Write(ref s_state", fbSrc, System.StringComparison.Ordinal);
        Assert.Contains("Volatile.Read(ref s_state)", fbSrc, System.StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultUpscaler_IsFsr1_AndVideoMenusKeepAllModesWith4kGuidance()
    {
        string repoRoot = TestPaths.RepoRoot;
        string settingsSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "game", "menu", "framework", "ClientSettings.cs"));
        string vortexUiSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "game", "menu", "vortex", "SettingsData.cs"));
        string classicUiSrc = System.IO.File.ReadAllText(System.IO.Path.Combine(repoRoot, "game", "menu", "dialogs", "DialogSettingsVideo.cs"));

        // S32-A: Default below-native upscaler is FSR 1 ("1"); FSR 2.2 remains selectable.
        Assert.Contains("c.Register(\"r_upscaler\", \"1\", save,", settingsSrc, System.StringComparison.Ordinal);

        Assert.Contains("(\"Bilinear\", \"0\"), (\"FSR 1\", \"1\"), (\"FSR 2.2\", \"2\")", vortexUiSrc, System.StringComparison.Ordinal);
        Assert.Contains("FSR 1 is the fast default", vortexUiSrc, System.StringComparison.Ordinal);
        Assert.Contains("4K", vortexUiSrc, System.StringComparison.Ordinal);

        Assert.Contains(".Add(\"Bilinear\", 0).Add(\"FSR 1\", 1).Add(\"FSR 2.2\", 2)", classicUiSrc, System.StringComparison.Ordinal);
        Assert.Contains("FSR 1 is the fast default", classicUiSrc, System.StringComparison.Ordinal);
        Assert.Contains("4K", classicUiSrc, System.StringComparison.Ordinal);
    }
}
