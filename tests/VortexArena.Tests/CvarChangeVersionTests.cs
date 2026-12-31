using System.Linq;
using VortexArena.Engine.Simulation;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Readers keep what they parsed until <see cref="CvarService.ChangeVersion"/> moves, so everything that can
/// change an answer has to move it: a value, but also a cvar coming into being or going away, which switches a
/// reader with a fallback for absent cvars.
/// </summary>
public class CvarChangeVersionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryChangeAReaderCanSee_MovesTheVersion(bool concurrent)
    {
        var store = new CvarService();
        if (concurrent) store.EnableConcurrentReads();
        int version = store.ChangeVersion;
        void Moved(string what) { Assert.True(store.ChangeVersion != version, what); version = store.ChangeVersion; }

        store.Set("snd_new", "");
        Moved("created by a set to the empty string");
        store.Set("snd_new", "0.5");
        Moved("given a value");
        store.Set("snd_new", "0.5");
        Assert.Equal(version, store.ChangeVersion);
        store.Register("snd_declared", "1");
        Moved("registered");
        Assert.True(store.Remove("snd_new"));
        Moved("removed");
        Assert.False(store.Remove("snd_new"));
        Assert.Equal(0f, store.GetFloat("snd_new"));
        Assert.Equal(version, store.ChangeVersion);
    }

    [Fact]
    public void AReadOfAnAbsentCvar_IsListedOnce_UntilItExists()
    {
        var store = new CvarService();
        for (int i = 0; i < 3; i++) store.GetFloat("never_registered");
        store.GetString("set_later");
        Assert.Equal(new[] { "never_registered", "set_later" }, store.UnregisteredReadNames.OrderBy(n => n));
        store.Set("set_later", "1");
        Assert.Equal(new[] { "never_registered" }, store.UnregisteredReadNames);
    }
}
