using VortexArena.Common.Input;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

public class MouseLookCvarsTests
{
    [Fact]
    public void ClientSettingsOverrideDifferentLocalServerSettings()
    {
        var client = new CvarService();
        client.Set("sensitivity", "1.3");
        client.Set("m_yaw", "0.019");
        client.Set("m_pitch", "-0.025");

        // A threaded local server has its own cvar store. Its sensitivity and
        // mouse axes must never control the local player's view.
        var server = new CvarService();
        server.Set("sensitivity", "3");
        server.Set("m_yaw", "0.1");
        server.Set("m_pitch", "0.2");

        Assert.Equal(1.3f, MouseLookCvars.Sensitivity(client));
        Assert.Equal(0.019f, MouseLookCvars.Yaw(client));
        Assert.Equal(-0.025f, MouseLookCvars.Pitch(client));
        Assert.Equal(3f, MouseLookCvars.Sensitivity(server));
        Assert.Equal(0.1f, MouseLookCvars.Yaw(server));
        Assert.Equal(0.2f, MouseLookCvars.Pitch(server));
    }

    [Fact]
    public void ChangesToClientSensitivityTakeEffectWithoutReconnecting()
    {
        var client = new CvarService();
        client.Set("sensitivity", "1.3");
        Assert.Equal(1.3f, MouseLookCvars.Sensitivity(client));

        client.Set("sensitivity", "2.1");
        Assert.Equal(2.1f, MouseLookCvars.Sensitivity(client));
    }

    [Fact]
    public void UnsetOrZeroSettingsPreserveOriginalMouseDefaults()
    {
        var client = new CvarService();
        Assert.Equal(3f, MouseLookCvars.Sensitivity(client));
        Assert.Equal(0.022f, MouseLookCvars.Yaw(client));
        Assert.Equal(0.022f, MouseLookCvars.Pitch(client));

        client.Set("sensitivity", "0");
        client.Set("m_yaw", "0");
        client.Set("m_pitch", "0");
        Assert.Equal(3f, MouseLookCvars.Sensitivity(client));
        Assert.Equal(0.022f, MouseLookCvars.Yaw(client));
        Assert.Equal(0.022f, MouseLookCvars.Pitch(client));
    }

    [Theory]
    [InlineData("1", 0.022f)]
    [InlineData("-1", -0.022f)]
    [InlineData("0.022", 0.022f)]
    [InlineData("-0.022", -0.022f)]
    public void ArchivedPitchSignConventionAndSignedPitchStillWork(string input, float expected)
    {
        var client = new CvarService();
        client.Set("m_pitch", input);
        Assert.Equal(expected, MouseLookCvars.Pitch(client));
    }
}
