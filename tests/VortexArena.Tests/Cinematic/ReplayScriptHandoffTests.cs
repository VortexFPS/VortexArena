using System.IO;
using VortexArena.Net.Cinematic;
using Xunit;

namespace VortexArena.Tests.Cinematic;

/// <summary>[T75 review] The Demos menu's "Play with script" request must not leak into a replay it was not meant for.</summary>
public class ReplayScriptHandoffTests
{
    [Fact]
    public void The_Replay_Of_The_Named_Demo_Gets_The_Script_Once()
    {
        var h = new ReplayScriptHandoff();
        string demo = Path.Combine(Path.GetTempPath(), "demos", "duel.xgd");
        h.Set(demo, "/s/take1.xgcs");
        Assert.Equal("/s/take1.xgcs", h.Take(Path.Combine(Path.GetTempPath(), "demos", ".", "duel.xgd")));
        Assert.Null(h.Take(demo));
    }

    [Fact]
    public void A_Replay_Of_Another_Demo_Clears_The_Request_Without_Using_It()
    {
        // The menu's replay refused before camera setup (parity, unreadable): a later `playdemo` of another recording
        // must not load the script, and the request must not survive it either.
        var h = new ReplayScriptHandoff();
        h.Set("/d/duel.xgd", "/s/take1.xgcs");
        Assert.Null(h.Take("/d/ctf.xgd"));
        Assert.False(h.HasPending);
        Assert.Null(h.Take("/d/duel.xgd"));
    }

    [Fact]
    public void A_Plain_Play_Clears_It()
    {
        var h = new ReplayScriptHandoff();
        h.Set("/d/duel.xgd", "/s/take1.xgcs");
        h.Clear();
        Assert.Null(h.Take("/d/duel.xgd"));
        Assert.Null(h.Take(""));
    }
}
