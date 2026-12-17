using System;
using System.Collections.Generic;
using VortexArena.Net.Replay;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T81] The replay time-control commands, shared by the native replay (NetGame) and the legacy .dem playback
/// (LegacyGame): one parser and one set of replies over any <see cref="IReplayTimeline"/>.
/// </summary>
public class ReplayTimelineCommandsTests
{
    private sealed class FakeTimeline : IReplayTimeline
    {
        public double Time { get; set; } = 30;
        public double Duration { get; set; } = 120;
        public float Speed { get; set; } = 1;
        public bool Paused { get; set; }
        public bool EndReached { get; set; }
        public double TickSeconds => 1.0 / 30;
        public int DiscontinuityGeneration { get; set; }
        public bool RefusesRewind { get; init; }
        public readonly List<string> Calls = new();
        public event Action<ReplayDiscontinuity>? Discontinuity;

        public bool Seek(double seconds)
        {
            Calls.Add($"seek {seconds:0.###}");
            Time = seconds;
            Discontinuity?.Invoke(new ReplayDiscontinuity(ReplayDiscontinuityKind.Seek, ++DiscontinuityGeneration, 0, seconds));
            return true;
        }

        public bool Step(int ticks)
        {
            Calls.Add($"step {ticks}");
            Paused = true;
            return true;
        }

        public void SetSpeed(float speed)
        {
            Calls.Add($"speed {speed:0.###}");
            if (float.IsNaN(speed) || (speed < 0 && RefusesRewind)) return;
            if (speed == 0) { Paused = true; return; }
            Speed = speed;
            Paused = false;
        }
    }

    private static (bool Handled, List<string> Printed) Run(IReplayTimeline? timeline, ReplayTriggerSchedule triggers, params string[] argv)
    {
        List<string> printed = new();
        bool handled = ReplayTimelineCommands.Run(argv, first => ReplayTimelineCommands.JoinTail(argv, first), timeline, triggers, printed.Add);
        return (handled, printed);
    }

    [Fact]
    public void EveryListedCommandIsAnswered_AndNothingElse()
    {
        ReplayTriggerSchedule triggers = new();
        foreach ((string name, string help) in ReplayTimelineCommands.All)
        {
            Assert.StartsWith(name, help);
            Assert.True(Run(new FakeTimeline(), triggers, name).Handled, name);
        }
        Assert.False(Run(new FakeTimeline(), triggers, "demo_bind", "x").Handled);
        Assert.False(Run(new FakeTimeline(), triggers).Handled);
    }

    [Fact]
    public void WithoutATimeline_SaysSo_ButStillSchedulesTriggers()
    {
        ReplayTriggerSchedule triggers = new();
        Assert.Equal(new[] { "not playing a demo" }, Run(null, triggers, "demo_seek", "10").Printed);
        Assert.Equal(new[] { "not playing a demo" }, Run(null, triggers, "demo_pause").Printed);
        Run(null, triggers, "demo_at", "1:30", "echo", "hi");
        Assert.Equal(1, triggers.Count);
    }

    [Fact]
    public void Seek_ParsesEveryForm()
    {
        FakeTimeline tl = new();
        ReplayTriggerSchedule triggers = new();
        Run(tl, triggers, "demo_seek", "1:30");
        Run(tl, triggers, "demo_seek", "-5");
        Run(tl, triggers, "demo_seek", "50%");
        Assert.Equal(new[] { "seek 90", "seek 85", "seek 60" }, tl.Calls);
        List<string> usage = Run(tl, triggers, "demo_seek", "soon").Printed;
        Assert.StartsWith("usage: demo_seek", usage[0]);
        Assert.Equal(3, tl.Calls.Count);
    }

    [Fact]
    public void Pause_TogglesAndResumesForward()
    {
        FakeTimeline tl = new();
        ReplayTriggerSchedule triggers = new();
        Run(tl, triggers, "demo_pause");
        Assert.True(tl.Paused);
        Run(tl, triggers, "demo_pause");
        Assert.False(tl.Paused);
        Assert.Contains("speed 1", tl.Calls);
    }

    [Fact]
    public void Speed_ReportsARefusedRewind()
    {
        FakeTimeline legacy = new() { RefusesRewind = true, Speed = 2 };
        ReplayTriggerSchedule triggers = new();
        List<string> printed = Run(legacy, triggers, "demo_speed", "-1").Printed;
        Assert.Contains("cannot rewind smoothly", printed[0]);
        Assert.Equal(2f, legacy.Speed);
        Assert.Equal(new[] { "demo paused" }, Run(legacy, triggers, "demo_speed", "0").Printed);
        Assert.True(legacy.Paused);
        Assert.Equal(new[] { "demo speed 0.5×" }, Run(legacy, triggers, "demo_speed", "0.5").Printed);
    }

    [Fact]
    public void Ladder_KeepsThePauseState()
    {
        FakeTimeline tl = new() { Paused = true };
        ReplayTriggerSchedule triggers = new();
        Run(tl, triggers, "demo_faster");
        Assert.Equal(2f, tl.Speed);
        Assert.True(tl.Paused);
        Run(tl, triggers, "demo_slower");
        Run(tl, triggers, "demo_slower");
        Assert.Equal(0.5f, tl.Speed);
    }

    [Fact]
    public void Step_DefaultsToOneTick()
    {
        FakeTimeline tl = new();
        ReplayTriggerSchedule triggers = new();
        Run(tl, triggers, "demo_step");
        Run(tl, triggers, "demo_step", "-3");
        Assert.Equal(new[] { "step 1", "step -3" }, tl.Calls);
        Assert.StartsWith("usage", Run(tl, triggers, "demo_step", "x").Printed[0]);
    }

    [Fact]
    public void At_SchedulesTheRestOfTheLine_AndFiresWhenCrossed()
    {
        FakeTimeline tl = new() { Time = 0 };
        ReplayTriggerSchedule triggers = new();
        // The legacy console hands over split arguments: a quoted command arrives as one, and is kept whole.
        Run(tl, triggers, "demo_at", "10", "echo hi; demo_pause");
        Run(tl, triggers, "demo_at", "20", "demo_speed", "2");
        using ReplayTriggerDriver driver = new(triggers, tl);
        List<string> fire = new();
        driver.Poll(fire);
        tl.Time = 15;
        driver.Poll(fire);
        Assert.Equal(new[] { "echo hi; demo_pause" }, fire);
        fire.Clear();
        tl.Time = 25;
        driver.Poll(fire);
        Assert.Equal(new[] { "demo_speed 2" }, fire);
        List<string> listed = Run(tl, triggers, "demo_at").Printed;
        Assert.Equal(3, listed.Count);
        Run(tl, triggers, "demo_at_clear", "10");
        Assert.Equal(1, triggers.Count);
        Run(tl, triggers, "demo_at_clear");
        Assert.Equal(0, triggers.Count);
        Assert.StartsWith("usage", Run(tl, triggers, "demo_at", "10").Printed[0]);
    }

    [Fact]
    public void Time_PrintsThePlayheadAndState()
    {
        FakeTimeline tl = new() { Time = 75.5, EndReached = true };
        string line = Run(tl, new ReplayTriggerSchedule(), "demo_time").Printed[0];
        Assert.Contains("75.500s", line);
        Assert.Contains("1:15.5 / 2:00.0", line);
        Assert.Contains("at end", line);
    }

    [Fact]
    public void JoinTail_JoinsFromTheGivenArgument()
    {
        string[] argv = { "demo_at", "5", "echo", "a b" };
        Assert.Equal("echo a b", ReplayTimelineCommands.JoinTail(argv, 2));
        Assert.Equal("", ReplayTimelineCommands.JoinTail(argv, 9));
    }
}
