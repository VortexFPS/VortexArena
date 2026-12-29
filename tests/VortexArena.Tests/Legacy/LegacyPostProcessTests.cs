using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Legacy;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Presentation;
using Xunit;

namespace VortexArena.Tests.Legacy;

public class LegacyPostProcessTests
{
    private static CvarService Player()
    {
        var c = new CvarService();
        c.Register(LegacyPostProcess.DamageBlurCvar, "0", CvarFlags.Save);
        c.Register(LegacyPostProcess.MaxAlphaCvar, "0", CvarFlags.Save);
        return c;
    }

    [Theory]
    [InlineData("4 0.5 0 0", 4f, 0.5f)]
    [InlineData("5.25 0.125 0 0", 5.25f, 0.125f)]
    [InlineData("  8   0.5", 8f, 0.5f)]
    [InlineData("9000 7 0 0", 32f, 1f)]      // the server's program chose it: bounded
    public void ReadsRadiusAndAlpha(string vector, float radius, float alpha)
    {
        Assert.True(LegacyPostProcess.ParseBlur(vector, out float r, out float a));
        Assert.Equal(radius, r, 4);
        Assert.Equal(alpha, a, 4);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0 0 0 0")]
    [InlineData("8 0 0 0")]
    [InlineData("0 0.5 0 0")]
    [InlineData("-8 0.5 0 0")]
    [InlineData("8")]
    [InlineData("nan nan 0 0")]
    [InlineData("8 infinity 0 0")]
    [InlineData("a b c d")]
    public void AnythingElseIsNoBlur(string? vector) => Assert.False(LegacyPostProcess.ParseBlur(vector, out _, out _));

    [Fact]
    public void ASessionBlursOnlyWhileItsProgramAsksForIt()
    {
        var session = new CvarService();
        CsqcEngineCvars.Register(session);
        Assert.False(LegacyPostProcess.ReadBlur(session, out _, out _));

        session.Set("r_glsl_postprocess_uservec1", "8 0.5 0 0");
        Assert.False(LegacyPostProcess.ReadBlur(session, out _, out _));   // the shader is off
        session.Set("r_glsl_postprocess", "1");
        Assert.True(LegacyPostProcess.ReadBlur(session, out _, out _));
        session.Set("r_glsl_postprocess_uservec1_enable", "0");
        Assert.False(LegacyPostProcess.ReadBlur(session, out _, out _));
    }

    [Fact]
    public void TheSettingIsOffByDefaultAndControlsBothCvars()
    {
        CvarService player = Player();
        Assert.False(LegacyPostProcess.DamageBlurVisible(player));

        // What the High and Ultra effects presets do: on its own that must not turn the blur on.
        player.Set(LegacyPostProcess.MaxAlphaCvar, "0.5");
        Assert.False(LegacyPostProcess.DamageBlurVisible(player));

        player.Set(LegacyPostProcess.MaxAlphaCvar, "0");
        LegacyPostProcess.SetDamageBlur(player, true);
        Assert.True(LegacyPostProcess.DamageBlurVisible(player));

        LegacyPostProcess.SetDamageBlur(player, false);
        Assert.False(LegacyPostProcess.DamageBlurVisible(player));
        Assert.Equal(0f, player.GetFloat(LegacyPostProcess.DamageBlurCvar));
        Assert.True(player.GetFloat(LegacyPostProcess.MaxAlphaCvar) > 0f);   // still bounds the blur under water
    }

    [Fact]
    public void TheSettingReachesARunningSession()
    {
        CvarService player = Player(), session = Player();
        using var sync = new LegacyCvarSync(player, session);
        LegacyPostProcess.SetDamageBlur(player, true);
        Assert.True(LegacyPostProcess.DamageBlurVisible(session));
        LegacyPostProcess.SetDamageBlur(player, false);
        Assert.False(LegacyPostProcess.DamageBlurVisible(session));
    }
}
