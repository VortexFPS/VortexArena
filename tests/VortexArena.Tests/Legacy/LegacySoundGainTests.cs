using VortexArena.Engine.Simulation;
using VortexArena.Legacy;
using Xunit;

namespace VortexArena.Tests.Legacy;

public class LegacySoundGainTests
{
    private static CvarService Cvars(params (string Name, string Value)[] values)
    {
        var c = new CvarService();
        foreach ((string name, string value) in values) c.Register(name, value);
        return c;
    }

    [Fact]
    public void ALocalSoundFollowsBothVolumeSliders()
    {
        CvarService c = Cvars(("volume", "0.5"), ("mastervolume", "0.4"));
        Assert.Equal(0.2f, LegacySoundGain.Linear(c, 1f, 0), 5);
        Assert.Equal(0.1f, LegacySoundGain.Linear(c, 0.5f, 0), 5);

        c.Set("volume", "1");
        Assert.Equal(0.4f, LegacySoundGain.Linear(c, 1f, 0), 5);
    }

    [Theory]
    [InlineData("volume")]
    [InlineData("mastervolume")]
    public void EitherSliderAtZeroIsSilence(string slider)
    {
        CvarService c = Cvars(("volume", "1"), ("mastervolume", "1"));
        c.Set(slider, "0");
        Assert.Equal(-80f, LegacySoundGain.Decibels(LegacySoundGain.Linear(c, 1f, 0)));
    }

    [Fact]
    public void TheChannelsOwnVolumeAppliesToo()
    {
        CvarService c = Cvars(("snd_channel0volume", "0.5"), ("snd_channel8volume", "0.25"), ("snd_staticvolume", "0.75"));
        Assert.Equal(0.5f, LegacySoundGain.Linear(c, 1f, 0), 5);
        Assert.Equal(0.25f, LegacySoundGain.Linear(c, 1f, 8), 5);
        Assert.Equal(0.75f, LegacySoundGain.Linear(c, 1f, 0, isStatic: true), 5);
        Assert.Equal(1f, LegacySoundGain.Linear(c, 1f, -1), 5);
        Assert.Equal(1f, LegacySoundGain.Linear(c, 1f, 200), 5);
    }

    [Fact]
    public void BadNumbersDoNotReachThePlayer()
    {
        CvarService c = Cvars(("volume", ""), ("mastervolume", "-1"));
        Assert.Equal(0f, LegacySoundGain.Linear(c, 1f, 0));                       // never negative
        Assert.Equal(1f, LegacySoundGain.Linear(Cvars(("volume", "")), 7f, 0));  // empty is unset; the sound's own volume stops at 1
        Assert.Equal(-80f, LegacySoundGain.Decibels(float.NaN));
    }

    [Fact]
    public void DecibelsAreCappedAtFourTimes()
    {
        Assert.Equal(0f, LegacySoundGain.Decibels(1f), 4);
        Assert.Equal(-6.0206f, LegacySoundGain.Decibels(0.5f), 3);
        Assert.Equal(LegacySoundGain.Decibels(4f), LegacySoundGain.Decibels(100f));
    }
}
