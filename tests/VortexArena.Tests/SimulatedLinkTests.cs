using System.Collections.Generic;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The artificial bad network (net_sim_latency, net_sim_jitter, net_sim_loss).</summary>
public class SimulatedLinkTests
{
    private static List<byte> Drain(SimulatedLink link, double now)
    {
        var got = new List<byte>();
        while (link.TryPop(now, out _, out _, out byte[] data))
            got.Add(data[0]);
        return got;
    }

    [Fact]
    public void Off_IsIdle()
    {
        var link = new SimulatedLink();
        Assert.True(link.Idle);
        link.Configure(0f, 0f, 0f);
        Assert.True(link.Idle);
        link.Configure(float.NaN, float.NaN, float.NaN);
        Assert.True(link.Idle);
    }

    [Fact]
    public void Delay_HoldsEachPacketForExactlyThatLong()
    {
        var link = new SimulatedLink();
        link.Configure(0.05f, 0f, 0f);
        link.Push(1.0, 1, reliable: false, new byte[] { 7 });
        Assert.Empty(Drain(link, 1.049));
        Assert.Equal(new byte[] { 7 }, Drain(link, 1.0501));
    }

    [Fact]
    public void SwitchingItOff_StillDeliversWhatIsHeld()
    {
        var link = new SimulatedLink();
        link.Configure(0.05f, 0f, 0f);
        link.Push(1.0, 1, reliable: true, new byte[] { 1 });
        link.Configure(0f, 0f, 0f);
        Assert.False(link.Idle);
        link.Push(1.01, 1, reliable: true, new byte[] { 2 });
        Assert.Equal(new byte[] { 1, 2 }, Drain(link, 1.06));
        Assert.True(link.Idle);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Jitter_NeverReordersAChannel(bool reliable)
    {
        var link = new SimulatedLink(3);
        link.Configure(0.02f, 0.05f, reliable ? 0.2f : 0f);
        for (int i = 0; i < 100; i++)
            link.Push(i * 0.005, 0, reliable, new[] { (byte)i });
        List<byte> got = Drain(link, 100.0);
        Assert.Equal(100, got.Count);
        for (int i = 0; i < got.Count; i++)
            Assert.Equal((byte)i, got[i]);
    }

    [Fact]
    public void Loss_DropsAboutThatShare_ButNeverAReliablePacket()
    {
        var link = new SimulatedLink(4);
        link.Configure(0.01f, 0f, 0.1f);
        for (int i = 0; i < 2000; i++)
        {
            link.Push(i * 0.01, 0, reliable: false, new byte[] { 0 });
            link.Push(i * 0.01, 1, reliable: true, new byte[] { 1 });
        }
        int unreliable = 0, reliable = 0;
        while (link.TryPop(1e6, out _, out bool r, out _))
            if (r) reliable++; else unreliable++;
        Assert.Equal(2000, reliable);
        Assert.InRange(unreliable, 1700, 1900);
        Assert.Equal(2000 - unreliable, link.Lost);
    }
}
