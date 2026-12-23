using System;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using Xunit;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

/// <summary>[T80 F2] Review round: the live playhead steps over a resumed blip's hole instead of playing it, and roster
/// catch-up obeys the delay like frames and markers.</summary>
public class RelayGapAndRosterTests
{
    private static RelayFrameBuffer Buffer() => new(Header());

    private static void Feed(RelayFrameBuffer b, DemoFrameEncoder e, int fromTick, int toTick)
    {
        for (int t = fromTick; t < toTick; t++)
            e.RecordTick(TimeAt(t), SceneAt(t, 100000));
    }

    [Fact]
    public void SkipGap_Steps_Over_A_Hole_But_Never_Past_The_Delay()
    {
        var clock = new RelayLiveClock { Delay = 10 };
        clock.Advance(0, 0, 50);
        Assert.Equal(40.0, clock.Playhead);
        Assert.False(clock.SkipGap(40.0 + 1.0 / 72, 50)); // a tick ahead: nothing to skip
        Assert.False(clock.SkipGap(40.9, 50));
        Assert.True(clock.SkipGap(80, 90));                // a 40 s hole, the new frames already 10 s old
        Assert.Equal(80.0, clock.Playhead);
        Assert.True(clock.SkipGap(120, 125));              // a hole whose far side is newer than the delay allows
        Assert.Equal(115.0, clock.Playhead);
        Assert.False(clock.SkipGap(double.NaN, 125));
    }

    [Fact]
    public void After_A_Blip_The_Live_Picture_Resumes_At_The_Configured_Delay()
    {
        var b = Buffer();
        var clock = new RelayLiveClock { Delay = 2 };
        var viewers = new RelayViewers(b, clock);
        var enc = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(b), TickRate, 1f);
        int t = 0;
        for (int i = 0; i < 72 * 5; i++, t++) // 5 s of match
        {
            Feed(b, enc, t, t + 1);
            viewers.Tick(TickDt);
        }
        for (int i = 0; i < 72 * 30; i++) // a 30 s blip: nothing arrives
            viewers.Tick(TickDt);
        enc.ForceKeyframe();               // the resumed link starts on a keyframe
        t += 72 * 30;
        for (int i = 0; i < 72 * 5; i++, t++) // 5 s after the resume
        {
            Feed(b, enc, t, t + 1);
            viewers.Tick(TickDt);
        }
        // Without the skip the playhead would still be ~28 s behind, inside the hole.
        Assert.InRange(clock.EffectiveDelay(b.NewestServerTime), 1.9, 2.2);
        Assert.NotNull(viewers.Live);
        Assert.InRange(viewers.Live!.Time + b.OriginServerTime, b.NewestServerTime - 2.2, b.NewestServerTime - 1.9);
    }

    [Fact]
    public void Roster_Catch_Up_Waits_For_The_Horizon()
    {
        var b = Buffer();
        var enc = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(b), TickRate, 1f);
        Feed(b, enc, 0, 72 * 10);
        b.Horizon = TimeAt(72 * 2);        // a delay of ~8 s
        b.AddRosterEntry(new DemoRosterEntry(3, "charlie", 0, "nyx", 0)); // joined at the live edge (t = 10 s)
        Assert.DoesNotContain(b.Header.Roster, e => e.Name == "charlie");
        Assert.DoesNotContain(b.View.Header.Roster, e => e.Name == "charlie");
        Assert.Equal(1, b.PendingRosterCount);
        b.AddRosterEntry(new DemoRosterEntry(3, "charlie", 0, "nyx", 0)); // deduplicated while pending
        Assert.Equal(1, b.PendingRosterCount);

        b.Horizon = TimeAt(72 * 10 - 2);
        Assert.DoesNotContain(b.Header.Roster, e => e.Name == "charlie");
        b.Horizon = TimeAt(72 * 10 - 1);   // the playhead reaches the join
        Assert.Contains(b.Header.Roster, e => e.Name == "charlie");
        Assert.Equal(0, b.PendingRosterCount);
    }

    [Fact]
    public void NextFrameTimeAfter_Finds_The_First_Later_Frame()
    {
        var b = Buffer();
        Assert.True(double.IsNaN(b.NextFrameTimeAfter(0)));
        var enc = new DemoFrameEncoder(new RelayBufferTests.BufferOutput(b), TickRate, 1f);
        Feed(b, enc, 0, 10);
        Feed(b, enc, 500, 510);
        Assert.Equal(TimeAt(1), b.NextFrameTimeAfter(TimeAt(0)), 4);
        Assert.Equal(TimeAt(500), b.NextFrameTimeAfter(TimeAt(9)), 4);
        Assert.True(double.IsNaN(b.NextFrameTimeAfter(TimeAt(509))));
    }
}
