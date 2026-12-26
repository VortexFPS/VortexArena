using System.Collections.Generic;
using System.Threading;
using VortexArena.Common.Diagnostics;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Unit coverage for the <see cref="Prof"/> rework (per-thread accumulators + hierarchy/self-time + the watchdog
/// phase marker). The collector (FrameProfiler) can only be exercised inside Godot, so these pin the pure
/// accumulation contract it depends on: inclusive vs self time, parent edges, the per-frame drain/reset, and that
/// scopes opened on a worker thread merge into the same drain.
/// </summary>
public sealed class ProfHierarchyTests
{
    [Fact]
    public void StreamingColumnsSeparateOverlappingWorkAndKeepWorstSingleCall()
    {
        StreamingProfile sample = default;
        sample.Add("stream.build", 7, 1, 7);
        sample.Add("stream.upload", 4.2, 3, 2.3);
        sample.Add("stream.predecode", 29, 2, 26);
        sample.Add("effects.spawn", 1.14, 9, .8);
        sample.Add("particles.cpu", 15, 1, 15);
        var line = new System.Text.StringBuilder();
        sample.AppendCsv(line);
        Assert.Equal(StreamingProfile.CsvHeader.Split(',').Length, line.ToString().Split(',').Length);
        Assert.Equal("7.000,29.000,0.000,4.200,3,2.300,1.140,9,0.800", line.ToString());
    }

    [Fact]
    public void ObserverLoopStartsAtThePinAndRepeatsExactlyAcrossLongRuns()
    {
        System.Numerics.Vector3 eye = new(-277, 196, 369), angles = new(5, 0, 0);
        Assert.Equal((eye, angles), ObserverSweep.At(eye, angles, 0, 180));
        Assert.Equal(eye.Y - 30, ObserverSweep.At(eye, angles, 45, 180).Eye.Y, 3);
        for (ulong i = 0; i < 180; ++i)
            Assert.Equal(ObserverSweep.At(eye, angles, i, 180), ObserverSweep.At(eye, angles, i + 18000000000UL, 180));
        Assert.Throws<System.ArgumentOutOfRangeException>(() => ObserverSweep.At(eye, angles, 0, 0));
    }

    private static void Drain(out Dictionary<string, double> incl, out Dictionary<string, double> self,
        out Dictionary<string, string> parent)
    {
        incl = new Dictionary<string, double>();
        self = new Dictionary<string, double>();
        parent = new Dictionary<string, string>();
        var counters = new Dictionary<string, double>();
        var alloc = new Dictionary<string, double>();
        Prof.SnapshotAndReset(incl, counters, alloc, self, parent);
    }

    [Fact]
    public void MovementTimelineReportsTickCountAndNeverCountsNestedNavigationTwice()
    {
        MovementProfile sample = default;
        sample.Add("sim.move", 15, 3, 7.25);
        sample.Add("move.link", .01, 18, .005);
        sample.Add("move.touch", .13, 18, .015);
        sample.Add("move.pm", 4.5, 18, .5);
        sample.Add("bots.fixcount", 3.75, 1, 3.75);
        sample.Add("bots.spawn", 3.5, 1, 3.5);
        sample.Add("bots.connect", 3.1, 1, 3.1);
        sample.Add("bot.think", 4, 2, 2.5);
        sample.Add("bot.strategy", 2, 2, 1);
        sample.Add("bot.rate", 1.8, 2, .9);
        sample.Add("bot.seed", .8, 2, .4);
        sample.Add("bot.path", .25, 1, .25);
        sample.Add("bot.dodge_los", .033, 5, .009);
        var line = new System.Text.StringBuilder();
        sample.AppendCsv(line);
        string[] fields = MovementProfile.CsvHeader.Split(',');
        string[] values = line.ToString().Split(',');
        Assert.Equal(fields.Length, values.Length);
        string Read(string name) => values[System.Array.IndexOf(fields, name)];
        Assert.Equal("3", Read("sim_ticks"));
        Assert.Equal("7.250", Read("sim_move_max_ms"));
        Assert.Equal("4.500", Read("move_phys_ms"));
        Assert.Equal("0.010", Read("move_link_ms"));
        Assert.Equal("0.130", Read("move_touch_ms"));
        Assert.Equal("3.750", Read("bot_roster_ms"));
        Assert.Equal("3.500", Read("bot_spawn_ms"));
        Assert.Equal("3.100", Read("bot_connect_ms"));
        Assert.Equal("4.000", Read("bot_think_ms"));
        Assert.Equal("0.800", Read("bot_seed_ms"));
        Assert.Equal("2.250", Read("bot_nav_ms"));
        Assert.Equal("0.033", Read("bot_dodge_los_ms"));
        Assert.Equal("5", Read("bot_dodge_los_calls"));
        Assert.Equal("0.000", Read("bot_aim_ms"));
    }

    [Fact]
    public void NestedScopes_RecordParentAndSelfTime()
    {
        Prof.Enabled = true;
        try
        {
            Drain(out _, out _, out _); // clear anything pending from another test

            using (Prof.Sample("outer"))
            {
                Spin(3);
                using (Prof.Sample("inner"))
                    Spin(3);
            }

            Drain(out var incl, out var self, out var parent);

            Assert.True(incl.ContainsKey("outer"));
            Assert.True(incl.ContainsKey("inner"));

            // Inner is a child of outer; outer is a frame root.
            Assert.Equal("outer", parent["inner"]);
            Assert.Equal("", parent["outer"]);

            // Inclusive(outer) covers inner; self(outer) excludes it. So inclusive ≥ self, and inner's inclusive
            // is accounted for in outer's inclusive-minus-self.
            Assert.True(incl["outer"] >= self["outer"]);
            Assert.True(incl["outer"] >= incl["inner"]);
            Assert.True(self["inner"] <= incl["inner"] + 1e-9);
            // outer's self should be (roughly) inclusive minus inner's inclusive — never negative.
            Assert.True(self["outer"] >= 0.0);
            Assert.True(self["outer"] <= incl["outer"] - incl["inner"] + 0.5);
        }
        finally { Prof.Enabled = false; Drain(out _, out _, out _); }
    }

    [Fact]
    public void Drain_ResetsBetweenFrames()
    {
        Prof.Enabled = true;
        try
        {
            using (Prof.Sample("a")) Spin(2);
            Drain(out var first, out _, out _);
            Assert.True(first.ContainsKey("a"));

            // Nothing opened this "frame" → the drain is empty (capacity retained, values cleared).
            Drain(out var second, out _, out _);
            Assert.False(second.ContainsKey("a"));
        }
        finally { Prof.Enabled = false; Drain(out _, out _, out _); }
    }

    [Fact]
    public void Disabled_IsNoOp()
    {
        Prof.Enabled = false;
        using (Prof.Sample("ghost")) Spin(1);
        Drain(out var incl, out _, out _);
        Assert.False(incl.ContainsKey("ghost"));
    }

    [Fact]
    public void WorkerThreadScopes_MergeIntoDrain()
    {
        Prof.Enabled = true;
        try
        {
            Drain(out _, out _, out _);

            var t = new Thread(() =>
            {
                using (Prof.Sample("worker.outer"))
                    using (Prof.Sample("worker.inner"))
                        Spin(2);
            });
            t.Start();
            t.Join();

            Drain(out var incl, out var _, out var parent);
            Assert.True(incl.ContainsKey("worker.outer"));
            Assert.True(incl.ContainsKey("worker.inner"));
            Assert.Equal("worker.outer", parent["worker.inner"]);
        }
        finally { Prof.Enabled = false; Drain(out _, out _, out _); }
    }

    [Fact]
    public void LeakedInnerScope_IsRepairedByOuterDispose()
    {
        Prof.Enabled = true;
        try
        {
            Drain(out _, out _, out _);

            // Leak "inner" (Dispose never called — the exception / using-spans-await class of bug), then close
            // "outer". Before the depth-identity fix, outer's Dispose popped INNER's frame, stranding outer's
            // frame forever and mis-charging every later pop on this thread.
            var outer = Prof.Sample("outer");
            var inner = Prof.Sample("inner");
            Spin(2);
            _ = inner; // intentionally not disposed
            outer.Dispose();

            Drain(out var incl, out _, out var parent);
            Assert.True(incl.ContainsKey("outer"));
            Assert.True(incl.ContainsKey("inner"));   // repaired: charged to its own name at unwind
            Assert.Equal("outer", parent["inner"]);

            // The stack is healthy again: a fresh root scope records as a root with sane magnitude.
            using (Prof.Sample("after")) Spin(2);
            Drain(out var incl2, out _, out var parent2);
            Assert.True(incl2.ContainsKey("after"));
            Assert.Equal("", parent2["after"]);
            Assert.InRange(incl2["after"], 0.0, 1000.0); // not an aged cross-frame bogus total
        }
        finally { Prof.Enabled = false; Drain(out _, out _, out _); }
    }

    [Fact]
    public void DoubleDispose_IsANoOp()
    {
        Prof.Enabled = true;
        try
        {
            Drain(out _, out _, out _);

            var a = Prof.Sample("a");
            Spin(1);
            a.Dispose();
            a.Dispose(); // second Dispose owns nothing — must not pop or charge anyone else's frame

            using (Prof.Sample("b")) Spin(1);
            Drain(out var incl, out _, out var parent);
            Assert.True(incl.ContainsKey("a"));
            Assert.True(incl.ContainsKey("b"));
            Assert.Equal("", parent["b"]); // stack healthy: the extra Dispose popped nothing
        }
        finally { Prof.Enabled = false; Drain(out _, out _, out _); }
    }

    [Fact]
    public void SessionLogNaming_IncludesPidSuffixAndPreservesChronologicalPruning()
    {
        var t0 = new System.DateTime(2026, 12, 12, 22, 30, 05, System.DateTimeKind.Local);
        string clientA = SessionLogNaming.BuildStem(t0, 1042);
        string clientB = SessionLogNaming.BuildStem(t0, 2099);
        Assert.Equal("session-20261212-223005-p1042", clientA);
        Assert.Equal("session-20261212-223005-p2099", clientB);
        Assert.NotEqual(clientA, clientB);

        // Lexicographical ordering across seconds stays chronological across both legacy and PID-suffixed stems.
        string[] files =
        [
            "logs/session-20261212-223004.log",
            "logs/session-20261212-223004.csv",
            $"logs/{clientA}.log",
            $"logs/{clientA}.csv",
            $"logs/{clientB}.log",
            $"logs/{clientB}.csv",
            "logs/session-20261212-223006-p12.log",
            "logs/session-20261212-223006-p12.csv",
            "logs/unrelated.log",
            "logs/session-20261212-223003.txt",
        ];

        // Keeping 2 newest sessions prunes the legacy 223004 pair and one of the two 223005 pairs,
        // while keeping the newest 223006 pair and ignoring unrelated files/extensions.
        var pruned = SessionLogNaming.SelectStemsToPrune(files, keepSessions: 2);
        Assert.Equal(2, pruned.Count);
        Assert.Equal("session-20261212-223004", pruned[0]);
        Assert.Equal(clientA, pruned[1]);
        Assert.Empty(SessionLogNaming.SelectStemsToPrune(files, keepSessions: 4));
    }

    /// <summary>Burn a few hundred microseconds of wall time so the Stopwatch-based scope records a nonzero span
    /// (and child time is strictly inside parent time) without depending on Thread.Sleep resolution.</summary>
    private static void Spin(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        double target = ms;
        long acc = 0;
        while (sw.Elapsed.TotalMilliseconds < target) acc++;
        if (acc < 0) System.Console.WriteLine(acc); // defeat dead-code elimination
    }
}
