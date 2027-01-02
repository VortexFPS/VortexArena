using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Physics;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Regression and fairness tests for <see cref="MovementTimeBudget"/> — the per-client real-time movement
/// allowance that prevents speed-hacking (sending >1× command time per real second) while letting honest players
/// ride through latency, jitter, packet loss, and brief hitches unthrottled.
/// </summary>
public class MovementTimeBudgetTests
{
    private const float ServerTick = 1f / 64f;
    private const float PerFrameTickBudget = 0.25f;

    [Fact]
    public void DoubleRateClient_IsHeldToRealTimeDistance()
    {
        // Honest client sends 1 command of dt = 1/64 s per server tick (1× real time).
        // Cheater sends 2 commands of dt = 1/64 s per server tick (2× real time) for 5 seconds.
        const int totalTicks = 64 * 5;
        var honestBudget = new MovementTimeBudget();
        var cheatBudget = new MovementTimeBudget();
        float honestDist = 0f, cheatDist = 0f;
        float honestSteadyDist = 0f, cheatSteadyDist = 0f;
        const float speed = 360f;

        for (int t = 1; t <= totalTicks; t++)
        {
            double now = t * (double)ServerTick;
            honestBudget.Refill(now);
            cheatBudget.Refill(now);

            if (honestBudget.TryConsume(ServerTick))
            {
                honestDist += speed * ServerTick;
                if (t > 64) honestSteadyDist += speed * ServerTick;
            }

            for (int c = 0; c < 2; c++)
            {
                if (cheatBudget.TryConsume(ServerTick))
                {
                    cheatDist += speed * ServerTick;
                    if (t > 64) cheatSteadyDist += speed * ServerTick;
                }
            }
        }

        Assert.Equal(0, honestBudget.ThrottledCommands);
        Assert.True(cheatBudget.ThrottledCommands > 250,
            $"expected excess 2x commands to be throttled, got {cheatBudget.ThrottledCommands}");

        // Total distance over 5s is 1x + initial 0.25s reserve + 1% skew (at most ~1.08x, nowhere near 2.0x).
        float totalRatio = cheatDist / honestDist;
        Assert.InRange(totalRatio, 0.98f, 1.10f);

        // Steady-state distance (seconds 1..5, after the one-time initial reserve) is strictly bounded at ~1.01x.
        float steadyRatio = cheatSteadyDist / honestSteadyDist;
        Assert.InRange(steadyRatio, 0.99f, 1.03f);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(144)]
    public void HonestClient_UnderLatencyJitterAndPacketLoss_IsNeverThrottled(int clientFps)
    {
        // Drive an honest client through SimulatedLink (100 ms RTT -> 50 ms one-way, 30 ms jitter, 5% packet loss)
        // sending a redundant tail of recent commands (mirroring ClientNet.SendInput) for 10 simulated seconds.
        var link = new SimulatedLink(seed: 12345 + clientFps);
        link.Configure(delaySeconds: 0.05f, jitterSeconds: 0.03f, loss: 0.05f);
        var budget = new MovementTimeBudget();
        var pending = new Queue<InputCommand>();
        var recent = new Queue<InputCommand>();
        const int redundancy = 16;

        double clientDt = 1.0 / clientFps;
        double nextClientSend = clientDt;
        uint nextSeq = 1;
        uint highestQueued = 0;
        uint lastProcessed = 0;

        const int totalServerTicks = 64 * 10;
        for (int t = 1; t <= totalServerTicks; t++)
        {
            double now = t * (double)ServerTick;

            // Client generates frames up to `now` and sends packets with a redundant tail over the lossy link.
            while (nextClientSend <= now + 1e-9)
            {
                var cmd = new InputCommand { Seq = nextSeq++, DeltaTime = (float)clientDt };
                recent.Enqueue(cmd);
                while (recent.Count > redundancy) recent.Dequeue();

                var w = new BitWriter();
                w.WriteByte((byte)recent.Count);
                foreach (InputCommand c in recent)
                    c.Serialize(w);
                link.Push(now, channel: 0, reliable: false, w.WrittenSpan.ToArray());

                nextClientSend += clientDt;
            }

            // Server receives whatever packets arrived by `now` and deduplicates by Seq.
            while (link.TryPop(now, out _, out _, out byte[] data))
            {
                var r = new BitReader(data);
                int count = r.ReadByte();
                for (int i = 0; i < count; i++)
                {
                    InputCommand c = InputCommand.Deserialize(ref r);
                    if (c.Seq > lastProcessed && c.Seq > highestQueued)
                    {
                        pending.Enqueue(c);
                        highestQueued = c.Seq;
                    }
                }
            }

            // Server drains up to PerFrameTickBudget per tick, gated by MovementTimeBudget.
            budget.Refill(now);
            float consumed = 0f;
            while (pending.Count > 0 && consumed < PerFrameTickBudget)
            {
                InputCommand c = pending.Dequeue();
                lastProcessed = c.Seq;
                Assert.True(budget.TryConsume(c.DeltaTime),
                    $"honest {clientFps} fps client was throttled at t={now:F3}s (allowance={budget.Allowance:F4})");
                consumed += c.DeltaTime;
            }
        }

        Assert.Equal(0, budget.ThrottledCommands);
    }

    [Fact]
    public void HonestClient_RecoveringFrom350msHitchBurst_IsNotThrottled()
    {
        var budget = new MovementTimeBudget();
        // Run normally for 1 second so the bucket is healthy, then stall for 0.35 s, then burst 21 commands (0.35 s).
        double now = 0.0;
        for (int t = 1; t <= 64; t++)
        {
            now = t * (double)ServerTick;
            budget.Refill(now);
            Assert.True(budget.TryConsume(ServerTick));
        }

        // 0.35 s of silence (22 ticks where no packets arrive): reserve refills up to MaxReserve (0.45 s).
        for (int t = 0; t < 22; t++)
        {
            now += ServerTick;
            budget.Refill(now);
        }

        // Burst of 21 commands at 60 fps (0.35 s total) arrives at once; drains across 2 ticks under PerFrameTickBudget.
        var pending = new Queue<float>();
        for (int i = 0; i < 21; i++)
            pending.Enqueue(1f / 60f);

        while (pending.Count > 0)
        {
            now += ServerTick;
            budget.Refill(now);
            float consumed = 0f;
            while (pending.Count > 0 && consumed < PerFrameTickBudget)
            {
                float dt = pending.Dequeue();
                Assert.True(budget.TryConsume(dt));
                consumed += dt;
            }
        }

        Assert.Equal(0, budget.ThrottledCommands);
    }

    [Fact]
    public void TimeResetOrLongPause_ResetsAllowanceCleanly()
    {
        var budget = new MovementTimeBudget();
        budget.Refill(10.0);
        // Drain completely.
        while (budget.TryConsume(0.05f)) { }
        Assert.False(budget.TryConsume(0.05f));

        // Map restart resets server time backwards.
        budget.Refill(0.015625);
        Assert.True(budget.TryConsume(0.05f));

        // Long pause (> 2 s) clamps back to InitialReserve instead of banking minutes of speed-hack credit.
        budget.Refill(120.0);
        Assert.Equal(MovementTimeBudget.InitialReserve, budget.Allowance, precision: 6);
    }

    [Fact]
    public void HonestClient_OnAServerThatDropsTime_IsNeverThrottled()
    {
        // A busy server, as at the start of a match: every step takes 125 ms and it sheds what it owes beyond
        // 100 ms (sv_overload_timedrop), so its world runs at about 80% of real time. The client keeps real time.
        const float step = 0.125f;
        const float frame = 1f / 128f;
        var sim = new SimulationLoop(new CollisionWorld())
        {
            BacklogDropSeconds = 0.1f,
        };
        var byWorldTime = new MovementTimeBudget();
        var byRealTime = new MovementTimeBudget();
        double real = 0;
        for (int i = 0; i < 80; i++)
        {
            real += step;
            sim.Advance(step);
            byWorldTime.Refill(sim.Time);
            byRealTime.Refill(real);
            for (float sent = 0f; sent < step - 1e-4f; sent += frame)
            {
                byWorldTime.TryConsume(frame);
                Assert.True(byRealTime.TryConsume(frame), $"throttled after {real:F2}s");
            }
        }

        Assert.True(sim.Time < real * 0.9, $"the world lost no time: {sim.Time:F2} of {real:F2}s");
        Assert.True(byWorldTime.ThrottledCommands > 50); // what players felt as being pulled back all the time
        Assert.Equal(0, byRealTime.ThrottledCommands);
    }

    [Fact]
    public void AfterTheServerStoodStill_TheWholeBacklogIsAccepted()
    {
        var budget = new MovementTimeBudget();
        double now = 0;
        for (int t = 0; t < 64; t++)
        {
            budget.Refill(now += ServerTick);
            budget.TryConsume(ServerTick);
        }

        now += 0.8;
        budget.Refill(now);
        for (int i = 0; i < 48; i++) // 0.8 s at 60 fps, drained over several ticks
        {
            if (i % 15 == 14)
                budget.Refill(now += ServerTick);
            Assert.True(budget.TryConsume(1f / 60f), $"command {i} was throttled");
        }
    }
}
