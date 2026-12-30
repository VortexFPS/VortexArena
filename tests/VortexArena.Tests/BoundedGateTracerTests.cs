using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The bounded-wait main-thread tracer (zero-hitch 2026-08-03, the cn.predict gate-contention fix):
/// uncontended and reentrant calls must reach the LIVE gated tracer unchanged; a gate held by another
/// thread past the timeout must degrade to the gate-free static-world twin WITHOUT blocking anywhere near
/// the worker's tick length — the property that turns a 10-25 ms mid-combat gate wait into a bounded ~2 ms.
/// </summary>
public class BoundedGateTracerTests
{
    /// <summary>A live-tracer stand-in that returns an unmistakable sentinel, so tests can tell which of
    /// the two paths (live vs static fallback) actually served a call.</summary>
    private sealed class SentinelTracer : ITraceService
    {
        public int Calls;
        public TraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, MoveFilter filter, Entity? ignore)
        {
            Calls++;
            return new TraceResult { Fraction = 0.123f, EndPos = new Vector3(9f, 9f, 9f) };
        }
        public int PointContents(Vector3 point) { Calls++; return 424242; }
        public bool CheckPvs(Vector3 viewpoint, Vector3 target) => true;
    }

    private static CollisionWorld FloorWorld()
    {
        var world = new CollisionWorld();
        world.AddBrush(Brush.FromBox(new Vector3(-4096, -4096, -64), new Vector3(4096, 4096, 0), SuperContents.Solid));
        world.BuildGrid();
        return world;
    }

    [Fact]
    public void Uncontended_UsesTheLiveTracer()
    {
        var live = new SentinelTracer();
        var tracer = new BoundedGateTracer(live, FloorWorld(), new object());

        TraceResult tr = tracer.Trace(new Vector3(0, 0, 100), Vector3.Zero, Vector3.Zero,
            new Vector3(0, 0, -100), MoveFilter.Normal, null);

        Assert.Equal(0.123f, tr.Fraction);   // the sentinel — the live path served it
        Assert.Equal(1, live.Calls);
    }

    [Fact]
    public void ReentrantOwner_UsesTheLiveTracer()
    {
        var live = new SentinelTracer();
        var gate = new object();
        var tracer = new BoundedGateTracer(live, FloorWorld(), gate);

        // Main-thread code that mutates the world under lock(gate) and traces inside keeps its old path:
        // TryEnter on an already-owned monitor succeeds immediately (reentrant).
        lock (gate)
        {
            TraceResult tr = tracer.Trace(new Vector3(0, 0, 100), Vector3.Zero, Vector3.Zero,
                new Vector3(0, 0, -100), MoveFilter.Normal, null);
            Assert.Equal(0.123f, tr.Fraction);
        }
        Assert.Equal(1, live.Calls);
    }

    [Fact]
    public void Contended_ManyTraces_ShareOneFrameBudget()
    {
        // The first live capture's lesson: a slide-move runs 4-8 traces, and each waiting just UNDER the
        // per-trace timeout re-created the 10-16ms frame with zero fallbacks. The FRAME budget must make
        // trace 2..N skip the wait once trace 1 spent it.
        var live = new SentinelTracer();
        var gate = new object();
        var tracer = new BoundedGateTracer(live, FloorWorld(), gate) { TimeoutMs = 25 };
        BoundedGateTracer.ResetFrame();
        double savedBudget = BoundedGateTracer.FrameWaitBudgetMs;
        BoundedGateTracer.FrameWaitBudgetMs = 25.0;   // one full per-trace timeout, then stop waiting
        try
        {
            using var held = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var worker = new Thread(() => { lock (gate) { held.Set(); release.Wait(); } });
            worker.Start();
            held.Wait();

            for (int i = 0; i < 8; i++)
                tracer.Trace(new Vector3(0, 0, 100), Vector3.Zero, Vector3.Zero,
                    new Vector3(0, 0, -100), MoveFilter.Normal, null);
            release.Set();
            worker.Join();

            Assert.Equal(0, live.Calls);   // all eight degraded to the static twin

            // The budget, asserted as the count it actually controls rather than as elapsed wall time.
            // Exactly one trace may wait: the first spends the whole 25 ms budget, and BudgetBlown then
            // refuses a wait to the other seven. Naive per-trace waiting would let all eight wait, which
            // is the ~8x25 ms frame this mechanism exists to prevent.
            //
            // This used to assert `sw.ElapsedMilliseconds < 120`, and that made the test flaky on the
            // macOS CI runner — four failures at 139-169 ms. Wall time here is one Monitor.TryEnter
            // timeout plus however long a loaded, oversubscribed runner takes to schedule eight
            // iterations, so the threshold was measuring the machine as much as the code. The wait COUNT
            // is a property of the budget alone.
            Assert.Equal(1, BoundedGateTracer.BudgetedWaitsSinceReset);
        }
        finally
        {
            BoundedGateTracer.FrameWaitBudgetMs = savedBudget;
            BoundedGateTracer.ResetFrame();
            BoundedGateTracer.FallbacksSinceRead = 0;
        }
    }

    /// <summary>The counterweight to the test above, and the reason its assertion means anything: with the
    /// frame budget effectively removed, EVERY trace is allowed its own wait. That is the pre-budget
    /// behaviour — 8 traces x TimeoutMs of waiting, the 10-16 ms frame with zero fallbacks that the first
    /// live capture showed — so a change that quietly stopped the budget from binding would turn the count
    /// above from 1 into 8 and be caught, rather than passing because nothing ever waits.
    ///
    /// <para>Runs at the default 2 ms timeout rather than the 25 ms one, because here all eight waits are
    /// actually paid and the point is the count, not the duration.</para></summary>
    [Fact]
    public void WithoutTheFrameBudget_EveryTraceWaitsSeparately()
    {
        var live = new SentinelTracer();
        var gate = new object();
        var tracer = new BoundedGateTracer(live, FloorWorld(), gate) { TimeoutMs = 2 };
        BoundedGateTracer.ResetFrame();
        double savedBudget = BoundedGateTracer.FrameWaitBudgetMs;
        BoundedGateTracer.FrameWaitBudgetMs = double.MaxValue;   // a budget that can never blow
        try
        {
            using var held = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var worker = new Thread(() => { lock (gate) { held.Set(); release.Wait(); } });
            worker.Start();
            held.Wait();

            for (int i = 0; i < 8; i++)
                tracer.Trace(new Vector3(0, 0, 100), Vector3.Zero, Vector3.Zero,
                    new Vector3(0, 0, -100), MoveFilter.Normal, null);
            release.Set();
            worker.Join();

            Assert.Equal(0, live.Calls);                                  // still all eight fell back
            Assert.Equal(8, BoundedGateTracer.BudgetedWaitsSinceReset);   // but each one paid for it
        }
        finally
        {
            BoundedGateTracer.FrameWaitBudgetMs = savedBudget;
            BoundedGateTracer.ResetFrame();
            BoundedGateTracer.FallbacksSinceRead = 0;
        }
    }

    [Fact]
    public void Contended_FallsBackToTheStaticWorld_Bounded()
    {
        var live = new SentinelTracer();
        var gate = new object();
        var tracer = new BoundedGateTracer(live, FloorWorld(), gate) { TimeoutMs = 2 };

        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var worker = new Thread(() => { lock (gate) { held.Set(); release.Wait(); } });
        worker.Start();
        held.Wait();   // the "combat tick": another thread owns the gate for a long time

        BoundedGateTracer.ResetFrame();   // a prior test may have spent this frame's wait budget
        int before = BoundedGateTracer.FallbacksSinceRead;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TraceResult tr = tracer.Trace(new Vector3(0, 0, 100), Vector3.Zero, Vector3.Zero,
            new Vector3(0, 0, -100), MoveFilter.Normal, null);
        sw.Stop();
        release.Set();
        worker.Join();

        // Served by the STATIC twin: the ray from z=100 to z=-100 hits the floor at z=0 (fraction 0.5),
        // nothing like the live sentinel — and the live tracer was never entered.
        Assert.Equal(0, live.Calls);
        Assert.Equal(0.5f, tr.Fraction, 2);
        Assert.Equal(before + 1, BoundedGateTracer.FallbacksSinceRead);
        // Bounded: nowhere near a combat tick's 10-25 ms hold (generous CI slack over the 2 ms timeout).
        Assert.True(sw.ElapsedMilliseconds < 100, $"trace blocked {sw.ElapsedMilliseconds}ms under contention");
    }

    [Fact]
    public void WorldOnlyTrace_NeverQueuesForTheGate()
    {
        // (perf 2026-11-19) A MOVE_WORLDONLY trace stops at the static world, which the sim worker never
        // writes: it is answered by the gate-free twin at once, also while the worker holds the gate for a
        // whole tick. It is not a fallback (nothing was given up) and it spends none of the frame's wait
        // budget - the ground-shadow, sound-occlusion and corona traces used to do both, every frame.
        CollisionWorld world = FloorWorld();
        var gate = new object();
        var live = new TraceService(world) { ConcurrencyGate = gate };
        var tracer = new BoundedGateTracer(live, world, gate) { TimeoutMs = 50 };
        Vector3 from = new(0, 0, 100), to = new(0, 0, -100);
        TraceResult expected = live.Trace(from, Vector3.Zero, Vector3.Zero, to, MoveFilter.WorldOnly, null);

        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var worker = new Thread(() => { lock (gate) { held.Set(); release.Wait(); } });
        worker.Start();
        held.Wait();

        BoundedGateTracer.ResetFrame();
        int fallbacks = BoundedGateTracer.FallbacksSinceRead;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TraceResult tr = tracer.Trace(from, Vector3.Zero, Vector3.Zero, to, MoveFilter.WorldOnly, null);
        sw.Stop();
        int waits = BoundedGateTracer.BudgetedWaitsSinceReset;
        release.Set();
        worker.Join();

        Assert.Equal(expected.Fraction, tr.Fraction);
        Assert.Equal(expected.EndPos, tr.EndPos);
        Assert.Equal(expected.PlaneNormal, tr.PlaneNormal);
        Assert.Equal(0, waits);
        Assert.Equal(fallbacks, BoundedGateTracer.FallbacksSinceRead);
        Assert.True(sw.ElapsedMilliseconds < 40, $"a world-only trace waited {sw.ElapsedMilliseconds}ms on the gate");
    }

    [Fact]
    public void WorldOnlyTrace_GoesToAnUnknownLiveTracer()
    {
        // The shortcut rests on knowing how the live tracer treats MOVE_WORLDONLY. A tracer that is not a
        // TraceService has made no such promise, so it is asked as before.
        var live = new SentinelTracer();
        var tracer = new BoundedGateTracer(live, FloorWorld(), new object());

        TraceResult tr = tracer.Trace(new Vector3(0, 0, 100), Vector3.Zero, Vector3.Zero,
            new Vector3(0, 0, -100), MoveFilter.WorldOnly, null);

        Assert.Equal(0.123f, tr.Fraction);
        Assert.Equal(1, live.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConcurrentStainRaysAndFallbacks_KeepSeparateWorldQueries(bool bih)
    {
        // Two stacks give the server sweep and the client's stain rays very different leaf counts.
        // Separate TraceServices over ONE CollisionWorld used to corrupt both results and list indices.
        var world = new CollisionWorld { UseBih = bih };
        for (int i = 0; i < 64; i++)
        {
            world.AddBrush(Brush.FromBox(new(48, -16, i * 4), new(80, 16, i * 4 + 2), SuperContents.Solid));
            if (i < 7)
                world.AddBrush(Brush.FromBox(new(-80, -16, i * 4), new(-48, 16, i * 4 + 2), SuperContents.Solid));
        }
        var gate = new object();
        var live = new TraceService(world) { ConcurrencyGate = gate };
        var client = new BoundedGateTracer(live, world, gate) { TimeoutMs = 0 };
        static Vector3 Hit(ITraceService tracer, int x, MoveFilter filter)
        {
            Vector3 box = filter == MoveFilter.WorldOnly ? Vector3.Zero : new(12, 12, 16);
            return tracer.Trace(new(x, 0, 300), -box, box, new(x, 0, -10), filter, null).EndPos;
        }
        // The prediction-side CheckSlick path is a one-unit player-box sweep under a busy gate.
        static float Ground(ITraceService tracer) =>
            tracer.Trace(new(-64, 0, 42.5f), new(-12, -12, -16), new(12, 12, 16),
                new(-64, 0, 41.5f), MoveFilter.NoMonsters, null).Fraction;
        Vector3 serverHit = Hit(live, 64, MoveFilter.Normal);
        Vector3 clientHit = Hit(live, -64, MoveFilter.WorldOnly);
        float ground = Ground(live);
        Assert.InRange(ground, 0.4f, 0.6f);
        Assert.True(serverHit.Z > clientHit.Z && clientHit.Z > 0);

        using var held = new ManualResetEventSlim(false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            lock (gate)
            {
                held.Set();
                try
                {
                    while (!stop.IsCancellationRequested)
                        Assert.Equal(serverHit, Hit(live, 64, MoveFilter.Normal));
                }
                catch (Exception error) { failure = error; }
            }
        });
        int before = BoundedGateTracer.FallbacksSinceRead;
        worker.Start();
        held.Wait();
        try
        {
            for (int i = 0; i < 64; i++)
            {
                for (int ray = 0; ray < 32; ray++)
                    Assert.Equal(clientHit, Hit(client, -64, MoveFilter.WorldOnly));
                Assert.Equal(ground, Ground(client));
                Assert.Equal(SuperContents.Solid, client.PointContents(new(-64, 0, 1)));
            }
            Assert.Equal(before + 128, BoundedGateTracer.FallbacksSinceRead);
        }
        finally
        {
            stop.Cancel();
            worker.Join();
            BoundedGateTracer.FallbacksSinceRead = before;
        }
        Assert.Null(failure);
    }

    [Fact]
    public void PredictionFollowsBlockEdits_WhileParticleWorkerKeepsItsSnapshot()
    {
        var world = FloorWorld();
        var client = new BoundedGateTracer(new TraceService(world), world, new object());
        static float Height(ITraceService tracer) =>
            tracer.Trace(new(32, 32, 80), Vector3.Zero, Vector3.Zero, new(32, 32, 4), MoveFilter.WorldOnly, null).EndPos.Z;
        Assert.Equal(4f, Height(client));
        world.SetChunkBrushes(0, 0, 0, 128,
            [Brush.FromBox(new(0, 0, 32), new(64, 64, 40), SuperContents.Solid)]);
        var worker = new TraceService(world.ShareForThread());
        Assert.InRange(Height(client), 40f, 41f);
        world.ClearChunkBrushes();
        Assert.Equal(4f, Height(client));
        Assert.InRange(Height(worker), 40f, 41f);
    }

    /// <summary>One lift, whose top is 40 units over the floor, that counts how often it is traced.</summary>
    private sealed class LiftProvider : TraceService.IEntityProvider
    {
        private static readonly Brush[] s_box = [Brush.FromBox(new(-64, -64, 0), new(64, 64, 40), SuperContents.Solid)];
        public readonly Entity Lift = new() { Solid = Solid.Bsp, Mins = new(-64, -64, 0), Maxs = new(64, 64, 40) };
        public int ModelLookups;
        public IReadOnlyList<Entity> SolidEntities => [Lift];
        public IReadOnlyList<Entity>? BspEntities => [Lift];
        public void EntitiesInBox(Vector3 mins, Vector3 maxs, List<Entity> results) { results.Clear(); results.Add(Lift); }
        public bool TryGetEntityBrushModel(Entity e, out IReadOnlyList<Brush> localBrushes, out EntityMatrix toWorld)
        {
            ModelLookups++;
            localBrushes = s_box;
            toWorld = EntityMatrix.FromQuakeEntity(e.Origin, e.Angles);
            return true;
        }
    }

    private static TraceResult Down(BoundedGateTracer tracer, float x)
        => tracer.TraceNoMonsters(new(x, 0, 100), Vector3.Zero, Vector3.Zero, new(x, 0, -10), null);

    [Fact]
    public void NoMonstersTrace_StillLandsOnALift_AndFollowsIt()
    {
        var world = FloorWorld();
        var entities = new LiftProvider();
        var gate = new object();
        var live = new TraceService(world, entities) { ConcurrencyGate = gate };
        var tracer = new BoundedGateTracer(live, world, gate);

        // Every spot across the lift's edge answers as the live tracer does, wherever the lift has gone.
        for (int step = 0; step < 4; step++)
        {
            entities.Lift.Origin = new Vector3(step * 300, 0, step * 8);
            BoundedGateTracer.ResetFrame();
            for (float x = -200; x <= 1200; x += 7)
            {
                TraceResult expected = live.Trace(new(x, 0, 100), Vector3.Zero, Vector3.Zero, new(x, 0, -10), MoveFilter.NoMonsters, null);
                TraceResult got = Down(tracer, x);
                Assert.Equal(expected.EndPos, got.EndPos);
                Assert.Equal(expected.PlaneNormal, got.PlaneNormal);
                Assert.Same(expected.Ent, got.Ent);
            }
            Assert.Same(entities.Lift, Down(tracer, step * 300).Ent);
        }
    }

    [Fact]
    public void NoMonstersTrace_AwayFromBrushModels_NeitherWaitsNorAsksTheEntities()
    {
        var world = FloorWorld();
        var entities = new LiftProvider();
        var gate = new object();
        var live = new TraceService(world, entities) { ConcurrencyGate = gate };
        var tracer = new BoundedGateTracer(live, world, gate) { TimeoutMs = 1 };
        BoundedGateTracer.ResetFrame();
        Assert.False(tracer.BrushModelNear(new(500, -1, 0), new(501, 1, 100)));
        Assert.True(tracer.BrushModelNear(new(0, -1, 0), new(1, 1, 100)));
        // just outside the lift: it may have moved this far since its bounds were copied
        Assert.True(tracer.BrushModelNear(new(90, -1, 0), new(91, 1, 100)));

        using var held = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var worker = new Thread(() => { lock (gate) { held.Set(); release.Wait(); } });
        worker.Start();
        held.Wait();
        int fallbacks = BoundedGateTracer.FallbacksSinceRead, lookups = entities.ModelLookups;
        try
        {
            TraceResult tr = Down(tracer, 500);
            Assert.True(tr.Fraction < 1f);
            Assert.Null(tr.Ent);
            Assert.Equal(0, BoundedGateTracer.BudgetedWaitsSinceReset);
            Assert.Equal(fallbacks, BoundedGateTracer.FallbacksSinceRead);
            Assert.Equal(lookups, entities.ModelLookups);

            // A copy older than its keep time no longer vouches for anything.
            Thread.Sleep(150);
            BoundedGateTracer.ResetFrame();
            Assert.True(tracer.BrushModelNear(new(500, -1, 0), new(501, 1, 100)));
        }
        finally
        {
            release.Set();
            worker.Join();
            BoundedGateTracer.ResetFrame();
            BoundedGateTracer.FallbacksSinceRead = 0;
        }
    }

    [Fact]
    public void BrushModelNear_AnUnknownLiveTracer_AlwaysSaysYes()
        => Assert.True(new BoundedGateTracer(new SentinelTracer(), FloorWorld(), new object()).BrushModelNear(new(500), new(501)));
}
