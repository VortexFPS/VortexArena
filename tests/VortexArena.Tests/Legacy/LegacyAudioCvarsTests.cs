using VortexArena.Engine.Simulation;
using VortexArena.Legacy;
using Xunit;

namespace VortexArena.Tests.Legacy;

public class LegacyAudioCvarsTests
{
    [Theory]
    [InlineData("mastervolume")]
    [InlineData("volume")]
    [InlineData("bgmvolume")]
    [InlineData("snd_staticvolume")]
    [InlineData("snd_channel8volume")]
    [InlineData("snd_channel1volume")]
    [InlineData("snd_entchannel4volume")]
    public void AudioVolumeNamesAreAllowed(string name) =>
        Assert.True(LegacyAudioCvars.IsVolumeSetting(name));

    [Theory]
    [InlineData("sensitivity")]
    [InlineData("fov")]
    [InlineData("cl_allow_uid2name")]
    [InlineData("sv_gravity")]
    [InlineData("snd_channel8pitch")]
    public void NonAudioNamesRemainPrivate(string name) =>
        Assert.False(LegacyAudioCvars.IsVolumeSetting(name));

    [Fact]
    public void CopiesSavedMusicVolumeAtConnection()
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register("bgmvolume", "0.2");
        session.Register("bgmvolume", "1");

        Assert.True(LegacyAudioCvars.Copy(player, session, "bgmvolume"));
        Assert.Equal("0.2", session.GetString("bgmvolume"));
        Assert.False(LegacyAudioCvars.Copy(player, session, "bgmvolume"));
    }

    [Fact]
    public void SliderChangesUpdateTheActiveSessionWithoutTouchingGameplay()
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register("bgmvolume", "1");
        session.Register("bgmvolume", "1");
        player.Register("sensitivity", "1.3");
        session.Register("sensitivity", "2.5");
        player.Changed += name => LegacyAudioCvars.Copy(player, session, name);

        player.Set("bgmvolume", "0.15");
        player.Set("sensitivity", "3");

        Assert.Equal("0.15", session.GetString("bgmvolume"));
        Assert.Equal("2.5", session.GetString("sensitivity"));
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("0; quit")]
    [InlineData("not a number")]
    public void RejectsMalformedAudioValues(string invalid)
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register("bgmvolume", invalid);
        session.Register("bgmvolume", "0.7");

        Assert.False(LegacyAudioCvars.Copy(player, session, "bgmvolume"));
        Assert.Equal("0.7", session.GetString("bgmvolume"));
    }

    [Fact]
    public void DoesNotCreateUnknownCvarsInPrivateSession()
    {
        var player = new CvarService();
        var session = new CvarService();
        player.Register("snd_channel8volume", "0.3");

        Assert.False(LegacyAudioCvars.Copy(player, session, "snd_channel8volume"));
        Assert.False(session.Has("snd_channel8volume"));
    }
}
