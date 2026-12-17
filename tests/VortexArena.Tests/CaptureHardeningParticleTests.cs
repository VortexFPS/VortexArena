using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Presentation;
using Xunit;

namespace VortexArena.Tests;

public sealed partial class CaptureHardeningTests
{
    // ---------------------------------------------------------------------------------------------
    //  ParticleCapturePolicy: step and preprocess pins
    // ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0, true, 60, 60, false)]   // frame-delta stepping → one step per captured frame
    [InlineData(45, true, 60, 60, false)]  // 45 does not divide 60: a carried remainder → pinned
    [InlineData(30, true, 60, 30, true)]   // 30 divides 60: a fixed pattern, kept as authored
    [InlineData(60, false, 60, 60, false)]
    [InlineData(120, true, 60, 60, false)] // faster than the capture: several steps a frame by remainder → pinned
    public void Particle_Step_Is_Pinned_To_Whole_Steps_Per_Captured_Frame(int fixedFps, bool interpolate, int captureFps,
        int wantFps, bool wantInterpolate)
    {
        ParticleStep p = ParticleCapturePolicy.Pin(new ParticleStep(fixedFps, interpolate, 0), captureFps);
        Assert.Equal(wantFps, p.FixedFps);
        Assert.Equal(wantInterpolate, p.Interpolate);
        Assert.Equal(0, p.Preprocess);
    }

    [Fact]
    public void Particle_Pin_Leaves_Nodes_Alone_Without_A_Capture_Rate()
        => Assert.Equal(new ParticleStep(0, true, 1.0), ParticleCapturePolicy.Pin(new ParticleStep(0, true, 1.0), 0));

    [Theory]
    [InlineData(1.0, 60)]
    [InlineData(0.5, 30)]
    [InlineData(2.0, 144)]
    [InlineData(0.1, 60)]
    [InlineData(1.0 / 3.0, 90)]
    [InlineData(0.0001, 60)]
    [InlineData(3.7, 240)]
    public void Pinned_Preprocess_Runs_The_Steps_The_Node_Asked_For_With_Half_A_Step_Of_Margin(double preprocess, int fps)
    {
        double pinned = ParticleCapturePolicy.PinPreprocess(preprocess, fps);
        int asked = (int)Math.Floor(preprocess * fps + 1e-9) + 1;
        Assert.Equal(asked, ParticleCapturePolicy.EngineSteps(pinned, fps));
        // Rounding-proof: nudging the value by far more than float error changes nothing.
        Assert.Equal(asked, ParticleCapturePolicy.EngineSteps(pinned * (1 + 1e-9), fps));
        Assert.Equal(asked, ParticleCapturePolicy.EngineSteps(pinned * (1 - 1e-9), fps));
        Assert.Equal(asked, ParticleCapturePolicy.EngineSteps((float)pinned, fps)); // the engine stores a float
        // Idempotent: a pooled node pinned again before each restart keeps its value.
        Assert.Equal(pinned, ParticleCapturePolicy.PinPreprocess(pinned, fps));
        Assert.Equal(pinned, ParticleCapturePolicy.Pin(new ParticleStep(fps, false, pinned), fps).Preprocess);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void No_Preprocess_Stays_None(double preprocess) => Assert.Equal(0, ParticleCapturePolicy.PinPreprocess(preprocess, 60));

    [Fact]
    public void Preprocess_Is_Capped()
        => Assert.Equal(ParticleCapturePolicy.MaxPreprocessSteps,
            ParticleCapturePolicy.EngineSteps(ParticleCapturePolicy.PinPreprocess(1e6, 240), 240));

    // ---------------------------------------------------------------------------------------------
    //  ParticleRestartWatch: restarts and discontinuities
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_Rising_Emitting_Edge_Is_A_Restart_Reported_In_Tracking_Order()
    {
        var watch = new ParticleRestartWatch();
        var emitting = new Dictionary<ulong, bool?> { [30] = false, [10] = true, [20] = false };
        watch.Track(30, false, oneShot: true);
        watch.Track(10, true, oneShot: false);
        watch.Track(20, false, oneShot: true);
        var restarted = new List<ulong>();
        watch.Poll(id => emitting[id], restarted);
        Assert.Empty(restarted); // nothing changed since tracking

        emitting[20] = true;
        emitting[30] = true;
        watch.Poll(id => emitting[id], restarted);
        Assert.Equal(new ulong[] { 30, 20 }, restarted); // tracking order, not id order

        restarted.Clear();
        watch.Poll(id => emitting[id], restarted);
        Assert.Empty(restarted); // still emitting: no second edge

        emitting[30] = false; // a one-shot finished...
        watch.Poll(id => emitting[id], restarted);
        emitting[30] = true;  // ...and the scene fired it again
        watch.Poll(id => emitting[id], restarted);
        Assert.Equal(new ulong[] { 30 }, restarted);
    }

    [Fact]
    public void Gone_Nodes_Are_Forgotten_And_The_Order_Of_The_Rest_Survives_Compaction()
    {
        var watch = new ParticleRestartWatch();
        for (ulong id = 1; id <= 20; id++)
            watch.Track(id, false, oneShot: false);
        for (ulong id = 1; id <= 15; id++)
            if (id % 2 == 1)
                watch.Forget(id);
        Assert.Equal(12, watch.Count);
        var restarted = new List<ulong>();
        // Node 20 vanished without a NodeRemoved (read says null): forgotten too.
        watch.Poll(id => id == 20 ? null : true, restarted);
        Assert.Equal(new ulong[] { 2, 4, 6, 8, 10, 12, 14, 16, 17, 18, 19 }, restarted);
        Assert.Equal(11, watch.Count);
        // Re-tracking a forgotten id appends it at the end; re-tracking a live one keeps its place.
        watch.Track(1, false, oneShot: false);
        watch.Track(2, true, oneShot: false);
        var restart = new List<ulong>();
        var reseed = new List<ulong>();
        watch.AtDiscontinuity(restart, reseed);
        Assert.Equal(new ulong[] { 2, 4, 6, 8, 10, 12, 14, 16, 17, 18, 19 }, restart);
        Assert.Equal(new ulong[] { 1 }, reseed);
    }

    [Fact]
    public void A_Discontinuity_Restarts_Looping_Emitters_And_Only_Reseeds_One_Shots()
    {
        var watch = new ParticleRestartWatch();
        watch.Track(1, emitting: true, oneShot: false);  // a looping torch: restart from the seek
        watch.Track(2, emitting: true, oneShot: true);   // a burst in flight: never re-fired
        watch.Track(3, emitting: false, oneShot: false); // switched off: stays off, new seed for when it starts
        var restart = new List<ulong>();
        var reseed = new List<ulong>();
        watch.AtDiscontinuity(restart, reseed);
        Assert.Equal(new ulong[] { 1 }, restart);
        Assert.Equal(new ulong[] { 2, 3 }, reseed);
        Assert.Throws<ArgumentNullException>(() => watch.Poll(null!, restart));
    }

    [Fact]
    public void Seeds_Are_Drawn_In_Node_Path_Order_Whatever_Order_The_Nodes_Entered()
    {
        // Two renders: the same two scene emitters enter the tree in opposite orders (an async load finished on a
        // different frame). After the stable ordering both draw their seeds for the same paths in the same order.
        var paths = new Dictionary<ulong, string> { [10] = "/root/Map/Torch2/Fire", [11] = "/root/Map/Torch1/Fire",
                                                    [20] = "/root/Map/Torch1/Fire", [21] = "/root/Map/Torch2/Fire" };
        List<ulong> renderA = Discontinuity(new ulong[] { 10, 11 });
        List<ulong> renderB = Discontinuity(new ulong[] { 21, 20 });
        ParticleRestartWatch.OrderStable(renderA, id => paths[id]);
        ParticleRestartWatch.OrderStable(renderB, id => paths[id]);
        Assert.Equal(renderA.Select(id => paths[id]), renderB.Select(id => paths[id]));
        Assert.Equal(new ulong[] { 11, 10 }, renderA);

        // Equal keys (nodes that are gone report "") keep their tracking order; null keys are treated as "".
        var ties = new List<ulong> { 5, 3, 4 };
        ParticleRestartWatch.OrderStable(ties, id => id == 4 ? "/a" : null!);
        Assert.Equal(new ulong[] { 5, 3, 4 }, ties);

        static List<ulong> Discontinuity(ulong[] entered)
        {
            var watch = new ParticleRestartWatch();
            foreach (ulong id in entered)
                watch.Track(id, emitting: true, oneShot: false);
            var restart = new List<ulong>();
            watch.AtDiscontinuity(restart, new List<ulong>());
            return restart;
        }
    }

    [Fact]
    public void A_Reparented_Node_Is_Recognised_And_Watched_Again()
    {
        // A reparent is NodeRemoved then NodeAdded. The node already carries the hook's fixed seed when it re-enters,
        // so the hook recognises it by WasTracked, not by "has no fixed seed".
        var watch = new ParticleRestartWatch();
        watch.Track(7, emitting: true, oneShot: false);
        watch.Forget(7);                                  // left the tree
        Assert.Equal(0, watch.Count);
        Assert.True(watch.WasTracked(7));
        Assert.False(watch.WasTracked(8));                // never ours (the game seeded it itself)
        watch.Track(7, emitting: true, oneShot: false);   // came back under its new parent
        var restart = new List<ulong>();
        watch.AtDiscontinuity(restart, new List<ulong>());
        Assert.Equal(new ulong[] { 7 }, restart);         // restarted at the seek like any other watched emitter

        // A node the poll finds freed is forgotten for good; one that left the tree is kept until it is freed.
        watch.Track(9, emitting: false, oneShot: false);
        watch.Forget(9);
        watch.Poll(id => id == 7 ? null : true, new List<ulong>());
        Assert.False(watch.WasTracked(7));
        Assert.True(watch.WasTracked(9));
        watch.PruneFreed(id => id != 9);
        Assert.False(watch.WasTracked(9));
        Assert.Equal(0, watch.KnownCount);
    }
}
