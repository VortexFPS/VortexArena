using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Simulation;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// The neural-bot subsystem: the baked navigation field, the geodesic distance field, the policy weight
/// format and its evaluator, the observation layout, and the action decode.
///
/// <para>Two of these are guards rather than tests of behaviour, and are the important ones.
/// <see cref="ObservationLayoutMatchesPythonMirror"/> catches the C#/Python layout skew that would
/// otherwise produce a policy quietly reading the wrong columns; <see cref="MoveTablesAgree"/> catches the
/// same skew between the runtime action decode and the training wire encoding.</para>
/// </summary>
[Collection("GlobalState")]
public class NeuralBotTests
{
    public NeuralBotTests()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        Cvars.RegisterDefaults();
    }

    [Fact]
    public void MovementWeapons_FollowTheActiveRegistryAfterReset()
    {
        GameRegistries.Bootstrap();
        var loco = new NeuralLocomotor(PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size))
        {
            UseExternalAction = true,
            DeferObservationBuild = true,
            PendingExternalAction = new NeuralAction { WeaponSelect = 0 },
        };
        loco.Think(new Player(), new MoveIntent { WeaponMovementAllowed = true }, null, null,
            Vector3.Zero, 0, 1f / 16, 320, traceFan: false);
        var original = loco.RequestedWeapon();
        Assert.Same(Weapons.ByName("blaster"), original);
        GameRegistries.Reset();
        GameRegistries.Bootstrap();
        Assert.NotSame(original, Weapons.ByName("blaster"));
        Assert.Same(Weapons.ByName("blaster"), loco.RequestedWeapon());
    }

    // =============================================================================================
    // NavField
    // =============================================================================================

    /// <summary>A room 1024 qu square with its floor at Z=0 and a ceiling 320 qu up.</summary>
    private static CollisionWorld Room(float half = 512f, float ceiling = 320f)
    {
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-half, -half, -64f), new Vector3(half, half, 0f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(-half, -half, ceiling), new Vector3(half, half, ceiling + 64f), SuperContents.Solid));
        w.BuildGrid();
        return w;
    }

    [Fact]
    public void Bake_FlatRoom_FindsAStandableFloorUnderEveryInteriorColumn()
    {
        CollisionWorld world = Room();
        Api.Services = new EngineServices(world);

        NavField field = NavFieldBaker.Bake(world, "room", 1);

        Assert.True(field.OccupiedColumns > 100, $"only {field.OccupiedColumns} columns found a floor");

        // A probe well inside the room must land on the floor with a full player's headroom.
        Assert.True(field.TrySampleBelow(new Vector3(0f, 0f, 32f), out FloorSpan s));
        Assert.Equal(0, s.FloorZ);
        Assert.Equal(320, s.CeilZ);
        Assert.True(s.Has(NavContent.Standable));
        Assert.True(s.SlopeDot > 200, $"a flat floor should read near-flat, got {s.SlopeDot}");
    }

    [Fact]
    public void Bake_LowCeiling_IsRecordedButNotStandable()
    {
        // 48 qu of headroom: the surface exists and the policy should see it, but a player does not fit.
        CollisionWorld world = Room(ceiling: 48f);
        Api.Services = new EngineServices(world);

        NavField field = NavFieldBaker.Bake(world, "crawl", 1);

        Assert.True(field.TrySampleBelow(new Vector3(0f, 0f, 8f), out FloorSpan s));
        Assert.Equal(48, s.CeilZ);
        Assert.False(s.Has(NavContent.Standable));
    }

    [Fact]
    public void Bake_StackedWalkways_FindBothLevels()
    {
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
        // A second floor 256 qu up, thick enough that the descent walks through it.
        w.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, 224f), new Vector3(256f, 256f, 256f), SuperContents.Solid));
        w.BuildGrid();
        Api.Services = new EngineServices(w);

        NavField field = NavFieldBaker.Bake(w, "stack", 1);

        ReadOnlySpan<FloorSpan> col = field.Column(field.Width / 2, field.Height / 2);
        Assert.True(col.Length >= 2, $"expected the upper and lower deck, found {col.Length} spans");
        // Descending order: the upper deck first.
        Assert.Equal(256, col[0].FloorZ);
        Assert.Equal(0, col[1].FloorZ);

        // A crosshair HERE is the surface hit (Z=256), not a player origin. It must select the upper deck
        // and return the origin of a body standing there, never silently route to the floor underneath.
        Assert.True(field.TryProjectSurfaceGoal(new Vector3(0f, 0f, 256f), out Vector3 goal));
        Assert.Equal(256f + NavDistanceField.OriginAboveFloor, goal.Z);
    }

    [Fact]
    public void SampleRing_WritesTheDocumentedNumberOfFloats_AndFlagsThePitAsHazard()
    {
        // A floor with a hole in the middle of one side.
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(0f, 512f, 0f), SuperContents.Solid));
        w.BuildGrid();
        Api.Services = new EngineServices(w);

        NavField field = NavFieldBaker.Bake(w, "ledge", 1);
        var probes = new float[NavField.ProbeFloats];
        // Stand near the edge looking at the void (+X is empty).
        field.SampleRing(new Vector3(-64f, 0f, 26f), Vector3.UnitX, probes, null, new Vector3(512f, 0f, 26f));

        Assert.Equal(96, NavField.ProbeFloats);
        // The forward probe of the outer ring is over the hole, so its hazard channel reads maximal.
        // Index: ring 2 (outermost), direction 0 (frame-forward), channel 2 (hazard) -- 4 channels now,
        // the fourth being the route delta.
        int idx = (2 * NavField.ProbeDirections + 0) * 4 + 2;
        Assert.Equal(1f, probes[idx]);
        // The backward probe is over solid floor, which reads safe.
        int back = (0 * NavField.ProbeDirections + 4) * 4 + 2;
        Assert.Equal(-1f, probes[back]);
        // With no route field the fourth channel is the straight-line delta: negative toward the goal
        // (+X), positive away from it.
        Assert.True(probes[(0 * NavField.ProbeDirections + 0) * 4 + 3] < 0f,
            "forward probe should close straight-line distance to the +X goal");
        Assert.True(probes[(0 * NavField.ProbeDirections + 4) * 4 + 3] > 0f,
            "backward probe should open straight-line distance to the +X goal");
    }

    [Fact]
    public void NavFieldIo_RoundTripsEverySpan()
    {
        CollisionWorld world = Room();
        Api.Services = new EngineServices(world);
        NavField original = NavFieldBaker.Bake(world, "room", 0xDEADBEEFUL);

        using var ms = new MemoryStream();
        NavFieldIo.Write(ms, original);
        ms.Position = 0;
        NavField? read = NavFieldIo.Read(ms);

        Assert.NotNull(read);
        Assert.Equal(original.MapName, read!.MapName);
        Assert.Equal(original.GeometryHash, read.GeometryHash);
        Assert.Equal(original.Width, read.Width);
        Assert.Equal(original.Height, read.Height);
        Assert.Equal(original.SpanCount, read.SpanCount);

        for (int y = 0; y < original.Height; y++)
        {
            for (int x = 0; x < original.Width; x++)
            {
                ReadOnlySpan<FloorSpan> a = original.Column(x, y);
                ReadOnlySpan<FloorSpan> b = read.Column(x, y);
                Assert.Equal(a.Length, b.Length);
                for (int i = 0; i < a.Length; i++)
                {
                    Assert.Equal(a[i].FloorZ, b[i].FloorZ);
                    Assert.Equal(a[i].CeilZ, b[i].CeilZ);
                    Assert.Equal(a[i].Content, b[i].Content);
                    Assert.Equal(a[i].JumpReachMask, b[i].JumpReachMask);
                }
            }
        }
    }

    [Fact]
    public void NavFieldIo_RejectsGarbageRatherThanThrowing()
    {
        using var ms = new MemoryStream(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        Assert.Null(NavFieldIo.Read(ms));
    }

    [Fact]
    public void GeometryHash_ChangesWhenTheGeometryDoes()
    {
        CollisionWorld a = Room();
        CollisionWorld b = Room(half: 640f);
        Assert.NotEqual(NavFieldIo.GeometryHash(a), NavFieldIo.GeometryHash(b));
        Assert.Equal(NavFieldIo.GeometryHash(a), NavFieldIo.GeometryHash(Room()));
    }

    [Fact]
    public void BakeParallel_MatchesTheSingleThreadedBake()
    {
        CollisionWorld world = Room(half: 384f);
        Api.Services = new EngineServices(world);

        NavField serial = NavFieldBaker.Bake(world, "room", 1);
        NavField parallel = NavFieldBaker.BakeParallel(world, "room", 1, threads: 4);

        Assert.Equal(serial.SpanCount, parallel.SpanCount);
        Assert.Equal(serial.OccupiedColumns, parallel.OccupiedColumns);
        for (int y = 0; y < serial.Height; y++)
            for (int x = 0; x < serial.Width; x++)
                Assert.Equal(serial.Column(x, y).Length, parallel.Column(x, y).Length);
    }

    // =============================================================================================
    // NavDistanceField
    // =============================================================================================

    [Fact]
    public void DistanceField_GrowsWithDistanceAndIsZeroAtTheGoal()
    {
        CollisionWorld world = Room(half: 512f);
        Api.Services = new EngineServices(world);
        NavField field = NavFieldBaker.Bake(world, "room", 1);

        var goal = new Vector3(-400f, 0f, 26f);
        NavDistanceField dist = NavDistanceField.Build(field, goal);

        Assert.True(dist.ReachedSpans > 100, $"only {dist.ReachedSpans} spans reachable in an open room");
        Assert.Equal(0f, dist.DistanceAt(goal));

        float near = dist.DistanceAt(new Vector3(-200f, 0f, 26f));
        float far = dist.DistanceAt(new Vector3(400f, 0f, 26f));
        Assert.True(near < far, $"near={near} should be closer than far={far}");
        Assert.True(dist.IsReachable(new Vector3(400f, 0f, 26f)));
    }

    [Fact]
    public void DistanceField_SeparateRoomsAreUnreachable()
    {
        // Two floors with a gap far wider than a jump between them.
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-512f, -256f, -64f), new Vector3(-256f, 256f, 0f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(1024f, -256f, -64f), new Vector3(1280f, 256f, 0f), SuperContents.Solid));
        w.BuildGrid();
        Api.Services = new EngineServices(w);

        NavField field = NavFieldBaker.Bake(w, "split", 1);
        NavDistanceField dist = NavDistanceField.Build(field, new Vector3(-384f, 0f, 26f));

        Assert.True(dist.IsReachable(new Vector3(-300f, 0f, 26f)));
        Assert.False(dist.IsReachable(new Vector3(1150f, 0f, 26f)));
    }

    // =============================================================================================
    // PolicyNetwork
    // =============================================================================================

    [Fact]
    public void PolicyWeights_RoundTripAndProduceIdenticalOutput()
    {
        PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size, seed: 42);
        var obs = new float[NeuralObservation.Size];
        for (int i = 0; i < obs.Length; i++) obs[i] = MathF.Sin(i * 0.37f);

        var before = new float[ActionSpace.Size];
        net.Evaluate(obs, new PolicyNetwork.Scratch(net), before);

        using var ms = new MemoryStream();
        net.Write(ms);
        ms.Position = 0;
        PolicyNetwork? reloaded = PolicyNetwork.Read(ms, out string? error);

        Assert.Null(error);
        Assert.NotNull(reloaded);
        Assert.Equal(net.InputSize, reloaded!.InputSize);
        Assert.Equal(net.OutputSize, reloaded.OutputSize);
        Assert.Equal(net.ParameterCount, reloaded.ParameterCount);

        var after = new float[ActionSpace.Size];
        reloaded.Evaluate(obs, new PolicyNetwork.Scratch(reloaded), after);
        for (int i = 0; i < before.Length; i++)
            Assert.Equal(before[i], after[i], 5);
    }

    [Fact]
    public void PolicyWeights_RejectGarbageWithAReasonRatherThanThrowing()
    {
        using var ms = new MemoryStream(new byte[64]);
        Assert.Null(PolicyNetwork.Read(ms, out string? error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void PolicyNetwork_ClampsWildInputsInsteadOfSaturatingToNaN()
    {
        // A bot falling into the void produces observation values far outside anything training saw. The
        // evaluator clips at 10 sigma precisely so that does not turn into a frozen or NaN action.
        PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size, seed: 7);
        var obs = new float[NeuralObservation.Size];
        Array.Fill(obs, 1e9f);

        var output = new float[ActionSpace.Size];
        net.Evaluate(obs, new PolicyNetwork.Scratch(net), output);

        Assert.All(output, v => Assert.True(float.IsFinite(v), "policy produced a non-finite output"));
    }

    // =============================================================================================
    // observation + action layout
    // =============================================================================================

    /// <summary>
    /// The C#/Python layout guard. <c>va_neural/layout.py</c>, in the NeuralBotLab repository, restates
    /// every section size, and its <c>verify()</c> compares the total against the host at handshake. This
    /// test pins the C# side of that contract so a section change here fails a build rather than a training
    /// run.
    ///
    /// <para>Skew is worth this much ceremony because nothing crashes when it happens: the network keeps
    /// producing plausible actions from misread columns, and the only symptom is a policy that stops
    /// improving.</para>
    /// </summary>
    [Fact]
    public void ObservationLayoutMatchesPythonMirror()
    {
        Assert.Equal(15, NeuralObservation.ProprioFloats);
        Assert.Equal(12, NeuralObservation.WeaponFloats);
        Assert.Equal(11, NeuralObservation.GoalFloats);
        Assert.Equal(4, NeuralObservation.AimFloats);
        Assert.Equal(8, NeuralObservation.HistoryFloats);
        Assert.Equal(8, NeuralObservation.PrevActionFloats);
        Assert.Equal(96, NavField.ProbeFloats);
        Assert.Equal(48, NavField.UpperProbeFloats);
        Assert.Equal(24, NeuralObservation.RouteFloats);
        Assert.Equal(64, MapFeatures.ObservationFloats);
        Assert.Equal(12, NeuralObservation.TraceFanFloats);
        Assert.Equal(5, NeuralObservation.OrientationFloats);
        Assert.Equal(7, NeuralObservation.PhysExtraFloats);
        Assert.Equal(8, NeuralObservation.TacticalFloats);
        Assert.Equal(322, NeuralObservation.LegacySize);
        Assert.Equal(576, NeuralObservation.V2Size);
        Assert.Equal(200, NeuralObservation.PatchFloats);
        Assert.Equal(24, NeuralObservation.RibbonExtraFloats);
        Assert.Equal(30, NeuralObservation.ContextFloats);
        Assert.Equal(32, NeuralObservation.LandingFloats);
        Assert.Equal(608, NeuralObservation.Size);

        // Offsets are a prefix sum of the sections; a gap or an overlap means someone edited one and not
        // the other.
        Assert.Equal(0, NeuralObservation.OffProprio);
        Assert.Equal(NeuralObservation.OffProprio + NeuralObservation.ProprioFloats, NeuralObservation.OffWeapon);
        Assert.Equal(NeuralObservation.OffWeapon + NeuralObservation.WeaponFloats, NeuralObservation.OffGoal);
        Assert.Equal(NeuralObservation.OffGoal + NeuralObservation.GoalFloats, NeuralObservation.OffAim);
        Assert.Equal(NeuralObservation.OffAim + NeuralObservation.AimFloats, NeuralObservation.OffHistory);
        Assert.Equal(NeuralObservation.OffHistory + NeuralObservation.HistoryFloats, NeuralObservation.OffPrevAction);
        Assert.Equal(NeuralObservation.OffPrevAction + NeuralObservation.PrevActionFloats, NeuralObservation.OffNavField);
        Assert.Equal(NeuralObservation.OffNavField + NavField.ProbeFloats, NeuralObservation.OffNavFieldUp);
        Assert.Equal(NeuralObservation.OffNavFieldUp + NavField.UpperProbeFloats, NeuralObservation.OffRoute);
        Assert.Equal(NeuralObservation.OffRoute + NeuralObservation.RouteFloats, NeuralObservation.OffFeatures);
        Assert.Equal(NeuralObservation.OffFeatures + MapFeatures.ObservationFloats, NeuralObservation.OffTraceFan);
        Assert.Equal(NeuralObservation.OffTraceFan + NeuralObservation.TraceFanFloats, NeuralObservation.OffOrientation);
        Assert.Equal(NeuralObservation.OffOrientation + NeuralObservation.OrientationFloats, NeuralObservation.OffPhysExtra);
        Assert.Equal(NeuralObservation.OffPhysExtra + NeuralObservation.PhysExtraFloats, NeuralObservation.OffTactical);
        Assert.Equal(NeuralObservation.OffTactical + NeuralObservation.TacticalFloats, NeuralObservation.OffPatch);
        Assert.Equal(NeuralObservation.LegacySize, NeuralObservation.OffPatch);
        Assert.Equal(NeuralObservation.OffPatch + NeuralObservation.PatchFloats, NeuralObservation.OffRibbonExtra);
        Assert.Equal(NeuralObservation.OffRibbonExtra + NeuralObservation.RibbonExtraFloats, NeuralObservation.OffContext);
        Assert.Equal(NeuralObservation.OffContext + NeuralObservation.ContextFloats, NeuralObservation.OffLanding);
        Assert.Equal(NeuralObservation.V2Size, NeuralObservation.OffLanding);
        Assert.Equal(NeuralObservation.OffLanding + NeuralObservation.LandingFloats, NeuralObservation.Size);
    }

    /// <summary>
    /// The exact string the host sends at handshake, pinned as a literal.
    ///
    /// <para>The size assertions above cannot see a size-preserving change: swap two equal-width sections,
    /// or repurpose the floats inside one, and 302 is still 302 on both sides while the columns mean
    /// different things. The descriptor carries names and order, so that change moves this literal.</para>
    ///
    /// <para>The same literal is asserted from Python in <c>tests/test_layout_descriptor.py</c>, in the
    /// separate <see href="https://github.com/VortexFPS/NeuralBotLab">VortexFPS/NeuralBotLab</see>
    /// repository. That separation is the whole mechanism: neither language reads the other's source, and
    /// neither repository builds the other, so the literal IS the contract and a layout change that updates
    /// only one side fails the other side's suite. Changing the layout means changing both, deliberately.</para>
    /// </summary>
    [Fact]
    public void LayoutDescriptorMatchesTheCrossLanguageContract()
    {
        const string expectedLegacy =
            "obs:proprio=15,weapon=12,goal=11,aim=4,history=8,prev_action=8,navfield=96,navfield_up=48," +
            "route=24,features=64,trace_fan=12,orientation=5,phys_extra=7,tactical=8" +
            "|act:move=9,jump=2,crouch=2,attack1=2,attack2=2,weapon=4,yaw=1,pitch=1" +
            "|wire=8";
        const string expectedV2 =
            "obs:proprio=15,weapon=12,goal=11,aim=4,history=8,prev_action=8,navfield=96,navfield_up=48," +
            "route=24,features=64,trace_fan=12,orientation=5,phys_extra=7,tactical=8," +
            "patch=200,ribbon_extra=24,context=30" +
            "|act:move=9,jump=2,crouch=2,attack1=2,attack2=2,weapon=4,yaw=1,pitch=1" +
            "|wire=8";
        const string expected =
            "obs:proprio=15,weapon=12,goal=11,aim=4,history=8,prev_action=8,navfield=96,navfield_up=48," +
            "route=24,features=64,trace_fan=12,orientation=5,phys_extra=7,tactical=8," +
            "patch=200,ribbon_extra=24,context=30,landing=32" +
            "|act:move=9,jump=2,crouch=2,attack1=2,attack2=2,weapon=4,yaw=1,pitch=1" +
            "|wire=8";

        Assert.Equal(expectedLegacy, NeuralLayoutDescriptor.BuildLegacy());
        Assert.Equal(0x0a87e28dc85c9e5eUL, NeuralLayoutDescriptor.Fingerprint(expectedLegacy));
        Assert.Equal(NeuralLayoutDescriptor.LegacyFingerprint, NeuralLayoutDescriptor.Fingerprint(expectedLegacy));

        Assert.Equal(expectedV2, NeuralLayoutDescriptor.BuildV2());
        Assert.Equal(0xc3ef4af651a12912UL, NeuralLayoutDescriptor.Fingerprint(expectedV2));
        Assert.Equal(NeuralLayoutDescriptor.V2Fingerprint, NeuralLayoutDescriptor.Fingerprint(expectedV2));

        Assert.Equal(expected, NeuralLayoutDescriptor.Build());

        // FNV-1a is hand-rolled in both languages precisely so this number is reproducible. If it drifts
        // while the descriptor above still matches, the hash implementations have diverged, not the layout.
        Assert.Equal(0xc3e0b62f77802cc3UL, NeuralLayoutDescriptor.Fingerprint(expected));
        Assert.Equal(NeuralLayoutDescriptor.CurrentFingerprint, NeuralLayoutDescriptor.Fingerprint(expected));
        Assert.Equal("c3e0b62f77802cc3", NeuralLayoutDescriptor.ShortForm);
    }

    /// <summary>
    /// The descriptor's observation widths account for every float in the vector. A section added to the
    /// observation but forgotten in the descriptor would otherwise travel undetected.
    /// </summary>
    [Fact]
    public void LayoutDescriptorCoversTheWholeObservation()
    {
        string obs = NeuralLayoutDescriptor.Build().Split('|')[0]["obs:".Length..];
        int total = obs.Split(',').Sum(section => int.Parse(section.Split('=')[1]));
        Assert.Equal(NeuralObservation.Size, total);
    }

    [Fact]
    public void ActionLayoutMatchesPythonMirror()
    {
        Assert.Equal(0, ActionSpace.MoveStart);
        Assert.Equal(9, ActionSpace.MoveCount);
        Assert.Equal(9, ActionSpace.JumpStart);
        Assert.Equal(11, ActionSpace.CrouchStart);
        Assert.Equal(13, ActionSpace.Attack1Start);
        Assert.Equal(15, ActionSpace.Attack2Start);
        Assert.Equal(17, ActionSpace.WeaponStart);
        Assert.Equal(21, ActionSpace.YawIndex);
        Assert.Equal(22, ActionSpace.PitchIndex);
        Assert.Equal(23, ActionSpace.Size);
        Assert.Equal(8, ActionEncoding.Size);
    }

    /// <summary>
    /// The runtime decode (logits to action) and the training wire encoding (index to action) keep separate
    /// copies of the nine-way wishmove table. They must agree, or a policy trained against one set of
    /// directions runs against another.
    /// </summary>
    [Fact]
    public void MoveTablesAgree()
    {
        for (int i = 0; i < ActionEncoding.MoveTable.Length; i++)
        {
            var wire = new float[ActionEncoding.Size];
            wire[0] = i;
            NeuralAction fromWire = ActionEncoding.Decode(wire);

            var logits = new float[ActionSpace.Size];
            logits[ActionSpace.MoveStart + i] = 1f;
            NeuralAction fromLogits = ActionSpace.Decode(logits, weaponAllowed: false, ReadOnlySpan<bool>.Empty);

            Assert.Equal(fromWire.MoveForward, fromLogits.MoveForward, 4);
            Assert.Equal(fromWire.MoveRight, fromLogits.MoveRight, 4);
        }
    }

    [Fact]
    public void Decode_WeaponPermitOff_MasksEveryAttackOutput()
    {
        var logits = new float[ActionSpace.Size];
        // Make the network want to fire everything and switch to the devastator.
        logits[ActionSpace.Attack1Start + 1] = 10f;
        logits[ActionSpace.Attack2Start + 1] = 10f;
        logits[ActionSpace.WeaponStart + 3] = 10f;
        logits[ActionSpace.MoveStart + 1] = 5f;

        ReadOnlySpan<bool> ready = stackalloc bool[] { true, true, true };
        NeuralAction denied = ActionSpace.Decode(logits, weaponAllowed: false, ready);

        Assert.False(denied.Attack1);
        Assert.False(denied.Attack2);
        Assert.Equal(-1, denied.WeaponSelect);
        // Movement is untouched: combat claims the weapon, not the legs.
        Assert.Equal(1f, denied.MoveForward, 3);

        NeuralAction allowed = ActionSpace.Decode(logits, weaponAllowed: true, ready);
        Assert.True(allowed.Attack1);
        Assert.Equal(2, allowed.WeaponSelect);   // index 2 = devastator
    }

    [Fact]
    public void Decode_UnavailableWeapon_IsNotSelected()
    {
        var logits = new float[ActionSpace.Size];
        logits[ActionSpace.WeaponStart + 3] = 10f;   // wants the devastator
        logits[ActionSpace.WeaponStart + 1] = 5f;    // second choice: blaster

        ReadOnlySpan<bool> onlyBlaster = stackalloc bool[] { true, false, false };
        NeuralAction a = ActionSpace.Decode(logits, weaponAllowed: true, onlyBlaster);

        Assert.Equal(0, a.WeaponSelect);   // index 0 = blaster, the best AVAILABLE option
    }

    [Fact]
    public void Decode_ViewDeltasAreRateClamped()
    {
        var logits = new float[ActionSpace.Size];
        logits[ActionSpace.YawIndex] = 1000f;
        logits[ActionSpace.PitchIndex] = -1000f;

        NeuralAction a = ActionSpace.Decode(logits, weaponAllowed: true, ReadOnlySpan<bool>.Empty);

        Assert.True(MathF.Abs(a.YawDelta) <= NeuralAction.MaxYawRate + 0.001f);
        Assert.True(MathF.Abs(a.PitchDelta) <= NeuralAction.MaxPitchRate + 0.001f);
        Assert.True(a.YawDelta > 0f && a.PitchDelta < 0f);
    }

    /// <summary>
    /// Wishmove is chosen in the GOAL frame and projected into the view frame at emit time. That late
    /// projection is what lets combat swing the view without the bot veering off its line, so it is worth
    /// pinning: the same action under two different view angles must produce the same WORLD direction.
    /// </summary>
    [Fact]
    public void ToMoveValues_SameWorldDirectionUnderAnyViewYaw()
    {
        var action = new NeuralAction { MoveForward = 1f, MoveRight = 0f };
        var frame = new Vector3(1f, 0f, 0f);   // goal is due +X

        Vector3 facingGoal = ActionSpace.ToMoveValues(action, frame, viewYaw: 0f, maxSpeed: 400f);
        Vector3 facingAway = ActionSpace.ToMoveValues(action, frame, viewYaw: 90f, maxSpeed: 400f);

        // Facing along +X: pure forward input.
        Assert.Equal(400f, facingGoal.X, 1);
        Assert.Equal(0f, facingGoal.Y, 1);

        // Facing 90 degrees away: the same world direction now needs a pure strafe, not a forward press.
        Assert.Equal(0f, facingAway.X, 1);
        Assert.Equal(400f, MathF.Abs(facingAway.Y), 1);
    }

    // =============================================================================================
    // MapFeatures
    // =============================================================================================

    [Fact]
    public void MapFeatures_ClassifiesAndResolvesAJumpPadExit()
    {
        var es = (EngineServices)Api.Services!;
        Entity dest = es.EntityTable.Spawn();
        dest.ClassName = "info_notnull";
        dest.TargetName = "pad_dest";
        dest.Origin = new Vector3(0f, 0f, 512f);

        Entity pad = es.EntityTable.Spawn();
        pad.ClassName = "trigger_push";
        pad.Origin = new Vector3(0f, 0f, 0f);
        pad.Mins = new Vector3(-64f, -64f, 0f);
        pad.Maxs = new Vector3(64f, 64f, 32f);
        pad.AbsMin = pad.Origin + pad.Mins;
        pad.AbsMax = pad.Origin + pad.Maxs;
        pad.Target = "pad_dest";
        pad.Height = 200f;

        var features = new MapFeatures();
        features.Build(es.EntityTable.All);

        MapFeature found = features.All.Single(f => f.Kind == MapFeatureKind.JumpPad);
        Assert.Equal(dest.Origin, found.Exit);
        // The flight time is the arc up to the apex plus the fall to the destination; a 512 qu climb with a
        // 200 qu apex margin is roughly a second at stock gravity.
        Assert.InRange(found.TransitTime, 0.3f, 6f);
    }

    [Fact]
    public void MapFeatures_ObservationIsZeroWhenNothingIsNearby()
    {
        var features = new MapFeatures();
        features.Build(Array.Empty<Entity>());

        var dest = new float[MapFeatures.ObservationFloats];
        Array.Fill(dest, 7f);
        features.WriteObservation(Vector3.Zero, Vector3.UnitX, dest);

        Assert.All(dest, v => Assert.Equal(0f, v));
    }

    [Fact]
    public void MapFeatures_HurtVolumeIsClassifiedAndFound()
    {
        var es = (EngineServices)Api.Services!;
        Entity hurt = es.EntityTable.Spawn();
        hurt.ClassName = "trigger_hurt";
        hurt.Origin = new Vector3(100f, 0f, 0f);
        hurt.Mins = new Vector3(-32f, -32f, 0f);
        hurt.Maxs = new Vector3(32f, 32f, 64f);
        hurt.AbsMin = hurt.Origin + hurt.Mins;
        hurt.AbsMax = hurt.Origin + hurt.Maxs;
        hurt.Dmg = 1000f;

        var features = new MapFeatures();
        features.Build(es.EntityTable.All);

        Assert.True(features.TryFind(new Vector3(100f, 0f, 32f), MapFeatureKind.Hurt, out MapFeature f));
        Assert.Equal(1000f, f.Damage);
        Assert.False(features.TryFind(new Vector3(500f, 0f, 32f), MapFeatureKind.Hurt, out _));
    }

    [Fact]
    public void MapFeatures_UsesLinkedWarpzoneExitInsteadOfTheTriggerCentre()
    {
        var es = (EngineServices)Api.Services!;
        var manager = new WarpzoneManager();
        manager.Spawn(Vector3.Zero, new Vector3(0f, 180f, 0f), "in", "out",
            new Vector3(-16f, -64f, -64f), new Vector3(16f, 64f, 64f));
        manager.Spawn(new Vector3(1000f, 0f, 0f), Vector3.Zero, "out", "in",
            new Vector3(-16f, -64f, -64f), new Vector3(16f, 64f, 64f));
        manager.Link();

        var features = new MapFeatures();
        features.Build(es.EntityTable.All, manager.Zones);

        MapFeature entry = features.All.Single(f => f.Kind == MapFeatureKind.Warpzone && f.Centre.X < 500f);
        Assert.Equal(new Vector3(1032f, 0f, 0f), entry.Exit);
        Assert.Equal(2, features.All.Count(f => f.Kind == MapFeatureKind.Warpzone));
    }

    // =============================================================================================
    // service wiring
    // =============================================================================================

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BotPopulation_DefaultPolicyAndLiveSwitchWorkFromEitherStartupMode(bool startEnabled)
    {
        Assert.Equal("auto", Cvars.String("bot_neural_weights"));
        Assert.Equal(16, Cvars.Int("bot_neural_hz"));
        foreach (string name in new[] { "bot_neural", "bot_neural_expert_aim_ownership",
                     "bot_neural_settle_guard", "bot_neural_bake", "bot_neural_tracefan" })
            Assert.True(Cvars.Bool(name), name);

        var world = new GameWorld(Room(), new List<EntityDict>
        {
            new("worldspawn"), new("info_player_deathmatch", new Vector3(0, 0, 32)),
        });
        world.Boot("dm", applyStartupOverrides: cv =>
        {
            if (!startEnabled) cv.Set("bot_neural", "0");
            cv.Set("bot_join_empty", "1");
            cv.Set("bot_number", "1");
        });
        for (int i = 0; i < 72 * 4; i++) world.Frame(SimulationLoop.TicRate);
        BotBrain brain = Assert.Single(world.Bots.Brains);
        Assert.Equal(startEnabled, brain.Locomotor is not null);
        if (!startEnabled)
        {
            Assert.Null(world.NeuralBots);
            Cvars.Set("bot_neural", "1");
            world.Frame(SimulationLoop.TicRate);
        }
        Assert.NotNull(brain.Locomotor);
        var service = world.NeuralBots!;
        Assert.Equal(PolicyCatalog.Best().Entry!.Path, service.LoadedWeightsPath);
        Assert.Null(service.LoadError);
        service.WaitForBake(TimeSpan.FromSeconds(10));
        Assert.NotNull(service.Field);
        Cvars.Set("bot_neural", "0");
        world.Frame(SimulationLoop.TicRate);
        Assert.Null(brain.Locomotor);
        Assert.Contains("Classic", world.NeuralStatus);
        Cvars.Set("bot_neural", "1");
        world.Frame(SimulationLoop.TicRate);
        Assert.Same(service, brain.Neural);
        Assert.NotNull(brain.Locomotor);
        Cvars.Set("bot_neural_weights", "missing.vxpw");
        world.Frame(SimulationLoop.TicRate);
        Assert.NotNull(service.LoadError);
        Assert.NotNull(brain.Locomotor);
        world.ApplyBotPolicy(NeuralBotService.DefaultWeightsPath);
        world.Frame(SimulationLoop.TicRate);
        Assert.Null(service.LoadError);
        Assert.Equal("wave10-mastery-v1-s6", brain.Neural!.Network!.Label);
    }

    [Fact]
    public void BotPopulation_NeuralSteeringWorksWithoutCacheAndBakeCanBeEnabledLive()
    {
        var world = new GameWorld(Room(), new List<EntityDict>
        {
            new("worldspawn"), new("info_player_deathmatch", new Vector3(0, 0, 32)),
        });
        world.Boot("dm", applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural_bake", "0");
            cv.Set("bot_neural_weights", NeuralBotService.DefaultWeightsPath);
            cv.Set("bot_join_empty", "1");
            cv.Set("bot_number", "1");
        });
        for (int i = 0; i < 72 * 5; i++) world.Frame(SimulationLoop.TicRate);
        var brain = Assert.Single(world.Bots.Brains);
        Assert.Null(world.NeuralBots!.Field);
        Assert.NotNull(brain.Locomotor);
        Assert.True(float.IsFinite(brain.LastInput.ViewAngles.Y));
        Cvars.Set("bot_neural_bake", "1");
        world.Frame(SimulationLoop.TicRate);
        Assert.NotNull(brain.Locomotor);
        world.NeuralBots.WaitForBake(TimeSpan.FromSeconds(10));
        Assert.NotNull(world.NeuralBots.Field);
        Assert.Same(world.NeuralBots, brain.Neural);
    }

    [Fact]
    public void Service_WithNoWeightFile_StaysNotReadyAndSaysWhy()
    {
        var messages = new List<string>();
        var svc = new NeuralBotService { Log = messages.Add };

        Assert.False(svc.LoadWeights("no/such/file.vxpw"));
        Assert.False(svc.Ready);
        Assert.Contains(messages, m => m.Contains("no weight file", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("classic steer", messages[0]);
    }

    [Fact]
    public void Service_RefusesAWeightFileOfTheWrongShape()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nb-shape-{Guid.NewGuid():N}.vxpw");
        try
        {
            // Right format, wrong observation size: exactly what a stale weight file looks like after the
            // observation layout changes.
            PolicyNetwork wrong = PolicyNetwork.CreateUntrained(NeuralObservation.Size - 1, ActionSpace.Size);
            using (FileStream fs = File.Create(path)) wrong.Write(fs);

            var messages = new List<string>();
            var svc = new NeuralBotService { Log = messages.Add };

            Assert.False(svc.LoadWeights(path));
            Assert.False(svc.Ready);
            Assert.Contains(messages, m => m.Contains("refusing to load", StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void Service_ForPreparedMap_IsReadyImmediately()
    {
        CollisionWorld world = Room();
        Api.Services = new EngineServices(world);
        NavField field = NavFieldBaker.Bake(world, "room", 1);
        PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);

        var svc = NeuralBotService.ForPreparedMap(net, field, new MapFeatures(), "room");

        Assert.True(svc.Ready);
        Assert.Contains("ready", svc.StatusLine);
    }

    // =============================================================================================
    // the whole pipeline, live
    // =============================================================================================

    /// <summary>
    /// A bot with a policy attached produces a usable command every think and does not throw. The policy is
    /// untrained, so this asserts nothing about where the bot goes; it asserts that the branch runs, the
    /// observation builds, the network evaluates, the action decodes and the physics accepts the result.
    /// </summary>
    [Fact]
    public void LiveLoop_NeuralBotProducesFiniteCommandsAndMoves()
    {
        var world = new GameWorld(FlatFloorWorld(), new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 32f)),
        })
        { MapName = "neuraltest" };
        world.Boot("dm");
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("skill", "8");

        NavField field = NavFieldBaker.Bake(world.Collision, "neuraltest", 1);
        var features = new MapFeatures();
        features.Build(world.Services.EntityTable.All);
        PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size, seed: 7);
        world.Bots.Neural = NeuralBotService.ForPreparedMap(net, field, features, "neuraltest");

        Cvars.Set("bot_neural", "1");
        // Empty flat box has no items/waypoints (goalless -> StopAtGoal=true); disable settle guard so
        // Wave 11 R4 immediate grounded braking does not hold the goalless untrained bot stationary at spawn.
        Cvars.Set("bot_neural_settle_guard", "0");
        // A Pro movement grade alone must not enable smooth gaze in this unguarded test.
        Cvars.Set("bot_movement_skill", ((int)BotMovementGrade.Pro).ToString());
        Cvars.Set("bot_neural_w26_weapons", "0");
        Cvars.Set("bot_neural_traversal_gaze", "0");
        Cvars.Set("bot_number", "1");

        // Fill, spawn, and run. The population's per-frame sync attaches the locomotor.
        for (int t = 0; t < 72 * 6; t++) world.Frame(SimulationLoop.TicRate);

        Assert.Single(world.Bots.Brains);
        BotBrain brain = world.Bots.Brains[0];
        Assert.NotNull(brain.Locomotor);

        Vector3 start = brain.Bot.Origin;
        float maxDisplacement = 0f;
        int movingTicks = 0;
        for (int t = 0; t < 72 * 6; t++)
        {
            world.Frame(SimulationLoop.TicRate);
            Assert.True(float.IsFinite(brain.LastInput.MoveValues.X), "wish-move went non-finite");
            Assert.True(float.IsFinite(brain.LastInput.ViewAngles.Y), "view angles went non-finite");
            if (brain.LastInput.MoveValues.LengthSquared() > 0) movingTicks++;
            maxDisplacement = MathF.Max(maxDisplacement, (brain.Bot.Origin - start).Length());
        }
        Assert.Equal(BotMovementGrade.Pro, brain.Locomotor.WeaponGrade);
        Assert.False(brain.Locomotor.GazeOn);

        // An untrained policy is not going anywhere in particular, but it is pressing keys, so the bot must
        // not be standing exactly still. Furthest displacement reached, not final position, for the same
        // reason BotLiveLoopTests uses it: a bot that wanders out and back is not a wedged bot.
        Assert.True(maxDisplacement > 16f,
            $"Neural bot (seed 7) reached only {maxDisplacement:F1} qu with movement input on {movingTicks} of 432 ticks.");
    }

    [Fact]
    public void LiveLoop_BotNeuralOff_LeavesTheClassicSteerInPlace()
    {
        var world = new GameWorld(FlatFloorWorld(), new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 32f)),
        })
        { MapName = "neuraloff" };
        world.Boot("dm");
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_neural", "0");
        Cvars.Set("bot_number", "1");

        NavField field = NavFieldBaker.Bake(world.Collision, "neuraloff", 1);
        PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
        world.Bots.Neural = NeuralBotService.ForPreparedMap(net, field, new MapFeatures(), "neuraloff");

        for (int t = 0; t < 72 * 5; t++) world.Frame(SimulationLoop.TicRate);

        Assert.Single(world.Bots.Brains);
        Assert.Null(world.Bots.Brains[0].Locomotor);
    }

    /// <summary>
    /// A bot told to run straight at a target on flat ground must actually run: about sv_maxspeed of
    /// ground speed, closing on the target the whole way.
    ///
    /// <para>Pins the thing the whole feature rests on. The scripted-forward probe in the env host was
    /// closing 24 qu/s where a running player does 320, and no amount of training fixes an action that
    /// does not move the bot.</para>
    /// </summary>
    [Fact]
    public void ExternalAction_HoldForward_RunsAtRoughlyFullSpeed()
    {
        var world = new GameWorld(FlatFloorWorld(), new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 32f)),
        })
        { MapName = "runtest" };
        world.Boot("dm");
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("skill", "10");

        NavField field = NavFieldBaker.Bake(world.Collision, "runtest", 1);
        PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size);
        world.Bots.Neural = NeuralBotService.ForPreparedMap(net, field, new MapFeatures(), "runtest");
        Cvars.Set("bot_neural", "1");
        Cvars.Set("bot_number", "1");

        for (int t = 0; t < 72 * 4 && world.Bots.Brains.Count == 0; t++) world.Frame(SimulationLoop.TicRate);
        Assert.Single(world.Bots.Brains);

        BotBrain brain = world.Bots.Brains[0];
        for (int t = 0; t < 12; t++) world.Frame(SimulationLoop.TicRate);   // let the sync attach + land
        Assert.NotNull(brain.Locomotor);

        var target = new Vector3(1600f, 0f, 24f);
        brain.IntentOverride = intent =>
        {
            intent.GoalPos = target;
            intent.CorridorA = target;
            intent.CorridorB = target;
            intent.AimRequired = false;
            intent.WeaponMovementAllowed = false;
            return intent;
        };
        brain.Locomotor!.UseExternalAction = true;
        // Index 1 in the wishmove table: straight forward in the GOAL frame.
        brain.Locomotor.PendingExternalAction = new NeuralAction { MoveForward = 1f, MoveRight = 0f, WeaponSelect = -1 };

        Vector3 start = brain.Bot.Origin;
        for (int t = 0; t < 72; t++) world.Frame(SimulationLoop.TicRate);   // one second
        float travelled = (brain.Bot.Origin - start).Length();

        // sv_maxspeed is 320 with ground friction and an acceleration ramp, so a second of running from a
        // standstill covers appreciably more than half of it. 24 qu/s (the observed failure) is 13x under.
        Assert.True(travelled > 180f,
            $"a bot holding forward covered only {travelled:F0} qu in one second; expected ~250-320");
        Assert.True((brain.Bot.Origin - target).Length() < (start - target).Length(),
            "the bot moved, but not toward the target");
    }

    // =============================================================================================
    // the training environment
    // =============================================================================================

    /// <summary>
    /// A scripted hold-forward policy must reach the target on stage 1 most of the time, and must score
    /// clearly better than random actions.
    ///
    /// <para><b>The most valuable test here.</b> It is the only one that asks whether the environment is
    /// SOLVABLE, and the bug it was written for was invisible to every other check: <c>bot_number</c> was 0
    /// while the env connected eight bots by hand, so fixcount disconnected them one per frame during
    /// warm-up. The env then stepped freed Player references. Position and velocity froze at their
    /// disconnect values, every observation stayed constant, every reward was the bare time penalty, and
    /// PPO dutifully learned nothing from 1.5M steps of a world where no action had any effect. Nothing
    /// threw. Nothing logged. The training curve just looked slow.</para>
    ///
    /// <para>A reward-shaping mistake, a broken action projection, a frozen world: all of them show up here
    /// as a scripted policy that cannot reach a point on flat ground.</para>
    /// </summary>
    [Fact]
    public void TrainingEnv_ScriptedForward_ArrivesOnFlatGroundAndBeatsRandom()
    {
        (float scriptedReward, float scriptedArrivals) = RunEnvEpisodes(scripted: true);
        (float randomReward, float randomArrivals) = RunEnvEpisodes(scripted: false);

        Assert.True(scriptedArrivals > 0.6f,
            $"hold-forward reached the target in only {scriptedArrivals:P0} of episodes on flat ground");
        Assert.True(scriptedReward > 0f,
            $"hold-forward scored {scriptedReward:F4}/step; a policy that arrives must score positive");
        Assert.True(scriptedReward > randomReward + 0.1f,
            $"hold-forward ({scriptedReward:F4}) barely beat random ({randomReward:F4}); " +
            "the reward does not distinguish progress from noise");
        Assert.True(randomArrivals < scriptedArrivals,
            $"random actions arrived {randomArrivals:P0} vs scripted {scriptedArrivals:P0}");
    }

    /// <summary>Run a few short episodes and return (mean reward per agent-step, arrival rate).</summary>
    private static (float Reward, float Arrivals) RunEnvEpisodes(bool scripted)
    {
        var cfg = new TrainingEnv.Config
        {
            Agents = 4,
            TicksPerStep = 4,
            MaxSteps = 400,
            Stage = CourseGenerator.Stage.Flat,
            Seed = 20260807,
            WeaponChance = 0f,          // stage 1 is locomotion; weapons only add a way to die
            PermitFlipChance = 0f,
            AimConstraintChance = 0f,
            TraceFan = false,           // the fan costs traces and changes nothing about arriving
        };
        var env = new TrainingEnv(cfg);

        int obsSize = TrainingEnv.ObservationSize;
        var obs = new float[cfg.Agents * obsSize];
        var rewards = new float[cfg.Agents];
        var dones = new byte[cfg.Agents];
        var trunc = new byte[cfg.Agents];
        var actions = new float[cfg.Agents * ActionEncoding.Size];
        var rng = new Random(7);

        env.Reset(obs);

        double rewardSum = 0;
        int steps = 0, arrived = 0, agentEpisodes = 0, episodes = 0;
        while (episodes < 4 && steps < 4000)
        {
            for (int i = 0; i < cfg.Agents; i++)
            {
                int o = i * ActionEncoding.Size;
                Array.Clear(actions, o, ActionEncoding.Size);
                if (scripted)
                {
                    actions[o] = 1f;                                   // straight forward in the goal frame
                    actions[o + 1] = steps % 8 == 0 ? 1f : 0f;         // a hop roughly every 0.44 s
                }
                else
                {
                    actions[o] = rng.Next(0, 9);
                    actions[o + 1] = rng.Next(0, 2);
                    actions[o + 6] = (float)(rng.NextDouble() * 2.0 - 1.0);
                }
            }

            env.Step(actions, obs, rewards, dones, trunc);
            for (int i = 0; i < rewards.Length; i++) rewardSum += rewards[i];
            steps++;

            if (!env.AllDone()) continue;
            (int a, int completed, _, _) = env.DetailedEpisodeSummary();
            arrived += a;
            agentEpisodes += completed;
            episodes++;
            env.Reset(obs);
        }

        return ((float)(rewardSum / Math.Max(1, steps * cfg.Agents)),
                agentEpisodes == 0 ? 0f : arrived / (float)agentEpisodes);
    }

    /// <summary>
    /// Walking the distance field from a point must move toward the goal, and stop at it.
    ///
    /// <para>This is what fills the observation's two corridor look-ahead slots during training. They used
    /// to be set to the goal itself, which made six of the 206 inputs constant while learning and
    /// informative at runtime — the policy learns to ignore an input that then starts carrying data.</para>
    /// </summary>
    [Fact]
    public void PointAlongRoute_WalksTowardTheGoalAndStopsThere()
    {
        CollisionWorld world = Room(half: 640f);
        Api.Services = new EngineServices(world);
        NavField field = NavFieldBaker.Bake(world, "room", 1);

        var goal = new Vector3(-500f, 0f, 26f);
        NavDistanceField dist = NavDistanceField.Build(field, goal);

        var from = new Vector3(500f, 0f, 26f);
        Vector3 near = dist.PointAlongRoute(from, 320f);
        Vector3 far = dist.PointAlongRoute(near, 320f);

        Assert.True(dist.DistanceAt(near) < dist.DistanceAt(from), "the first look-ahead did not close on the goal");
        Assert.True(dist.DistanceAt(far) < dist.DistanceAt(near), "the second look-ahead did not close further");
        // The walk covers roughly the requested distance, give or take one lattice step.
        Assert.InRange((near - from).Length(), 200f, 520f);

        // Standing on the goal, there is nowhere further to walk.
        Vector3 atGoal = dist.PointAlongRoute(goal, 320f);
        Assert.True((atGoal - goal).Length() < 64f, $"walking from the goal moved {(atGoal - goal).Length():F0} qu");
    }

    [Fact]
    public void PointAlongRoute_ClimbsStairsToAnUpperPlatform()
    {
        var world = new CollisionWorld();
        // Lower landing, four 16-qu treads, then an upper landing. Each tread is two lattice cells wide so
        // the baked route has an unambiguous gradual ascent rather than a one-cell sampling accident.
        world.AddBrush(Brush.FromBox(new Vector3(-512f, -192f, -64f),
            new Vector3(-128f, 192f, 0f), SuperContents.Solid));
        for (int i = 0; i < 4; i++)
        {
            float x0 = -128f + i * 64f;
            float top = (i + 1) * 16f;
            world.AddBrush(Brush.FromBox(new Vector3(x0, -192f, -64f),
                new Vector3(x0 + 64f, 192f, top), SuperContents.Solid));
        }
        world.AddBrush(Brush.FromBox(new Vector3(128f, -192f, -64f),
            new Vector3(512f, 192f, 64f), SuperContents.Solid));
        world.BuildGrid();
        Api.Services = new EngineServices(world);

        NavField field = NavFieldBaker.Bake(world, "stairs", 1);
        var from = new Vector3(-384f, 0f, NavDistanceField.OriginAboveFloor);
        var goal = new Vector3(384f, 0f, 64f + NavDistanceField.OriginAboveFloor);
        NavDistanceField dist = NavDistanceField.Build(field, goal);
        Assert.True(dist.DistanceAt(from) < NavDistanceField.Unreachable,
            "the baked stair route should connect the lower and upper floors");

        Vector3 cursor = from;
        float previous = dist.DistanceAt(cursor);
        for (int i = 0; i < 16 && (cursor - goal).Length() >= 48f; i++)
        {
            Vector3 next = dist.PointAlongRoute(cursor, 64f);
            float remaining = dist.DistanceAt(next);
            Assert.True(remaining <= previous, $"route distance increased at sample {i}: {previous} -> {remaining}");
            Assert.True((next - cursor).LengthSquared() > 1f, $"route stalled at sample {i}: {cursor}");
            cursor = next;
            previous = remaining;
        }

        Assert.True(cursor.Z >= 64f + NavDistanceField.OriginAboveFloor - 1f,
            $"route never climbed onto the upper platform: {cursor}");
        Assert.True((cursor - goal).Length() < 64f, $"route stopped short of the upper target: {cursor}");
    }

    /// <summary>
    /// Adding furniture to a terrain course must not make it dramatically harder to traverse.
    ///
    /// <para>Stage 4 is stage 3 plus a jump pad, a teleporter and a hazard. Those are shortcuts and a
    /// penalty for falling; none of them should block the route. The first version placed them on the
    /// straight line from spawn to target, which on a wandering terrain course either floats in the void or
    /// lands square on the one platform the route needs — and a 256 qu lethal box across the only way
    /// through makes the episode impossible. Measured, the scripted runner went from 7.0% arrivals on
    /// stage 3 to 0.7% on stage 4, and twelve million steps of training on that lottery drove the policy
    /// backwards.
    ///
    /// <para>Comparing the two generators' reachability directly is the cheap guard: if a stage-4 course
    /// cannot route from spawn to target, the furniture is in the way.</para>
    /// </summary>
    [Fact]
    public void Furniture_DoesNotBlockTheRouteItDecorates()
    {
        int terrainOk = 0, furnitureOk = 0;
        const int trials = 12;

        for (int seed = 0; seed < trials; seed++)
        {
            terrainOk += RouteExists(CourseGenerator.Stage.Terrain, seed) ? 1 : 0;
            furnitureOk += RouteExists(CourseGenerator.Stage.Furniture, seed) ? 1 : 0;
        }

        Assert.True(terrainOk >= trials - 2, $"the terrain generator itself is broken: {terrainOk}/{trials} routable");
        // Furniture is allowed to cost a course or two to chance, not most of them.
        Assert.True(furnitureOk >= terrainOk - 2,
            $"furniture blocked routes: terrain {terrainOk}/{trials} routable, furniture {furnitureOk}/{trials}");
    }

    [Fact]
    public void FocusedAdvancedStages_GenerateRoutableMandatoryCourses()
    {
        const int trials = 24; // covers all three transit/trick variants across several rotations
        int transits = 0, tricks = 0;
        var failedTransits = new List<string>();
        var failedTricks = new List<int>();
        for (int seed = 0; seed < trials; seed++)
        {
            bool transitOk = RouteExists(CourseGenerator.Stage.Transits, seed);
            bool trickOk = RouteExists(CourseGenerator.Stage.TrickJumps, seed);
            transits += transitOk ? 1 : 0;
            tricks += trickOk ? 1 : 0;
            if (!transitOk)
            {
                CourseGenerator.Course c = CourseGenerator.Generate(CourseGenerator.Stage.Transits, 7919 + seed);
                string kind = c.Warpzones.Count > 0 ? "warpzone"
                    : c.Entities.Any(e => e.ClassName == "trigger_push") ? "jump-pad" : "teleporter";
                failedTransits.Add($"{seed}:{kind}");
            }
            if (!trickOk) failedTricks.Add(seed);
        }

        Assert.True(transits >= trials - 2,
            $"generated transit routes: {transits}/{trials} routable; failed {string.Join(",", failedTransits)}");
        Assert.True(tricks >= trials - 2,
            $"generated trick-jump routes: {tricks}/{trials} routable; failed {string.Join(",", failedTricks)}");
        Assert.False(TrainingEnv.StageUsesRealMaps(CourseGenerator.Stage.Transits));
        Assert.False(TrainingEnv.StageUsesRealMaps(CourseGenerator.Stage.TrickJumps));
    }

    /// <summary>Can the baked field route from this generated course's spawn to its target?</summary>
    private static bool RouteExists(CourseGenerator.Stage stage, int seed)
    {
        CourseGenerator.Course course = CourseGenerator.Generate(stage, 7919 + seed);
        Api.Services = new EngineServices(course.World);
        Cvars.RegisterDefaults();

        // The hazard volumes are entities, so spawn them before baking or the field cannot see them.
        var es = (EngineServices)Api.Services!;
        foreach ((string cn, Vector3 origin, Vector3 mins, Vector3 maxs, string tgt, string tname) in course.Entities)
        {
            Entity e = es.EntityTable.Spawn();
            e.ClassName = cn;
            e.Origin = origin;
            e.Mins = mins; e.Maxs = maxs;
            e.AbsMin = origin + mins; e.AbsMax = origin + maxs;
            e.Target = tgt; e.TargetName = tname;
            if (cn == "trigger_hurt") e.Dmg = 1000f;
            if (cn == "trigger_push") e.Height = 180f;
            MapMover.IndexRegister(e);
        }

        var warpzones = new WarpzoneManager();
        foreach (CourseGenerator.WarpzoneSpec wz in course.Warpzones)
            warpzones.Spawn(wz.Origin, wz.Angles, wz.TargetName, wz.Target, wz.Mins, wz.Maxs);
        if (course.Warpzones.Count > 0) warpzones.Link();

        NavField field = NavFieldBaker.Bake(course.World, $"{stage}{seed}", 1, es.EntityTable.All);
        var features = new MapFeatures();
        features.Build(es.EntityTable.All, warpzones.Zones);
        NavDistanceField.RegisterWarps(field, features);
        NavDistanceField dist = NavDistanceField.Build(field, course.Target);
        return dist.IsReachable(course.Spawn);
    }

    // =============================================================================================
    // stage 6: real maps and the held-out split
    // =============================================================================================

    /// <summary>
    /// The held-out eval maps must never enter the training pool, however the map list asks for them.
    ///
    /// <para>This is the guard on risk R-N1. Training on all 32 maps and then reporting on all 32 cannot
    /// detect memorisation, and the failure is silent: the numbers look good and mean nothing. Naming a
    /// held-out map explicitly is the most likely way someone reintroduces it, so that is what this asserts
    /// against.</para>
    /// </summary>
    [Fact]
    public void MapCourseSource_RefusesHeldOutMapsEvenWhenAskedForThemByName()
    {
        if (!TestPaths.HasData) return;   // no content checkout; nothing to pool

        // Ask for exactly the held-out set plus one trainable map.
        string asked = string.Join(",", MapCourseSource.HeldOut) + ",stormkeep";
        MapCourseSource source;
        try
        {
            source = new MapCourseSource(TestPaths.Data, asked);
        }
        catch (InvalidOperationException)
        {
            return;   // stormkeep is not installed either, so there is no pool to check
        }

        Assert.DoesNotContain(source.Pool, m =>
            MapCourseSource.HeldOut.Contains(m, StringComparer.OrdinalIgnoreCase));
        Assert.Contains("stormkeep", source.Pool, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// An episode drawn from a real map must be a route the bot could actually run: a reachable target, far
    /// enough away to be worth measuring.
    ///
    /// <para>An unreachable A/B pair is not a hard episode, it is an impossible one, and a curriculum full
    /// of them teaches the policy that arriving is not achievable.</para>
    /// </summary>
    [Fact]
    public void MapCourseSource_DrawsReachableRoutesOfUsefulLength()
    {
        if (!TestPaths.HasData) return;

        MapCourseSource source;
        try
        {
            source = new MapCourseSource(TestPaths.Data, "stormkeep");
        }
        catch (InvalidOperationException)
        {
            return;   // stormkeep not installed
        }

        var draw = source.NextEpisode(new Random(4), minRouteLength: 700f);
        if (draw is null) return;   // a graphless map is reported, not asserted on

        (MapCourseSource.PreparedMap map, Vector3 spawn, Vector3 target, NavDistanceField dist) = draw.Value;
        Assert.Equal("stormkeep", map.Name);
        Assert.True(map.Field.OccupiedColumns > 1000, $"only {map.Field.OccupiedColumns} baked columns");
        Assert.True(dist.IsReachable(spawn), "the drawn origin cannot reach the drawn target");
        Assert.True(dist.DistanceAt(spawn) >= 700f, "the drawn route is shorter than the requested minimum");
        Assert.NotEqual(spawn, target);
    }

    // =============================================================================================
    // Tier A & B correctness, SIMD parity, and performance regression guards
    // =============================================================================================

    [Fact]
    public void DistanceField_VerticalReachRejectsImpossibleClimbAndAcceptsValidDrop()
    {
        // Two adjacent platforms with a 200 qu vertical cliff between them (no stairs, no jump pad).
        // Forward jump height is ~48 qu so climbing 200 qu is impossible, while dropping 200 qu is valid.
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-256f, -192f, -64f), new Vector3(0f, 192f, 0f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(0f, -192f, -64f), new Vector3(256f, 192f, 200f), SuperContents.Solid));
        w.BuildGrid();
        Api.Services = new EngineServices(w);

        NavField field = NavFieldBaker.Bake(w, "cliff", 1);
        var lowPos = new Vector3(-128f, 0f, NavDistanceField.OriginAboveFloor);
        var highPos = new Vector3(128f, 0f, 200f + NavDistanceField.OriginAboveFloor);

        // Goal on upper ledge: lower deck cannot climb a 200 qu sheer cliff.
        NavDistanceField toHigh = NavDistanceField.Build(field, highPos);
        Assert.True(toHigh.DistanceAt(highPos) == 0f);
        Assert.False(toHigh.IsReachable(lowPos), "200 qu sheer climb must be rejected by reverse Dijkstra");

        // Goal on lower floor: upper ledge can validly drop 200 qu down toward the goal.
        NavDistanceField toLow = NavDistanceField.Build(field, lowPos);
        Assert.True(toLow.DistanceAt(lowPos) == 0f);
        Assert.True(toLow.IsReachable(highPos), "200 qu drop down must be accepted by reverse Dijkstra");
        Assert.True(toLow.DistanceAt(highPos) < NavDistanceField.Unreachable);
    }

    [Fact]
    public void PointAlongRoute_FollowsParentPointersThroughJumpPadTransit()
    {
        // Two disconnected platforms separated by a 700 qu void, bridged solely by a jump pad.
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-512f, -192f, -64f), new Vector3(0f, 192f, 0f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(700f, -192f, -64f), new Vector3(1212f, 192f, 0f), SuperContents.Solid));
        w.BuildGrid();

        var es = new EngineServices(w);
        Api.Services = es;
        Cvars.RegisterDefaults();

        Entity dest = es.EntityTable.Spawn();
        dest.ClassName = "info_notnull";
        dest.TargetName = "pad_landing";
        dest.Origin = new Vector3(860f, 0f, 26f);
        MapMover.IndexRegister(dest);

        Entity pad = es.EntityTable.Spawn();
        pad.ClassName = "trigger_push";
        pad.Origin = new Vector3(-96f, 0f, 8f);
        pad.Mins = new Vector3(-64f, -64f, 0f);
        pad.Maxs = new Vector3(64f, 64f, 48f);
        pad.AbsMin = pad.Origin + pad.Mins;
        pad.AbsMax = pad.Origin + pad.Maxs;
        pad.Target = "pad_landing";
        pad.Height = 180f;
        MapMover.IndexRegister(pad);

        NavField field = NavFieldBaker.Bake(w, "padroute", 1, es.EntityTable.All);
        var features = new MapFeatures();
        features.Build(es.EntityTable.All);
        NavDistanceField.RegisterWarps(field, features);

        var start = new Vector3(-384f, 0f, NavDistanceField.OriginAboveFloor);
        var goal = new Vector3(1088f, 0f, NavDistanceField.OriginAboveFloor);
        NavDistanceField dist = NavDistanceField.Build(field, goal);

        Assert.True(dist.IsReachable(start), "platform A should reach platform B via the jump pad");

        Vector3 cur = start;
        float prevDist = dist.DistanceAt(cur);
        bool crossedVoid = false;
        for (int i = 0; i < 20 && (cur - goal).Length() >= 64f; i++)
        {
            Vector3 next = dist.PointAlongRoute(cur, 160f);
            float nextDist = dist.DistanceAt(next);
            Assert.True(nextDist < prevDist, $"parent-pointer route must strictly descend: step {i} {prevDist} -> {nextDist}");
            if (cur.X < 100f && next.X > 650f) crossedVoid = true;
            cur = next;
            prevDist = nextDist;
        }

        Assert.True(crossedVoid, "PointAlongRoute should traverse the jump-pad transit link across the void");
        Assert.True((cur - goal).Length() < 64f, $"route failed to arrive at goal on platform B: ended at {cur}");
    }

    [Fact]
    public void SampleRings_MatchesSeparateFloorAndOverheadSamplers()
    {
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, 160f), new Vector3(256f, 256f, 192f), SuperContents.Solid));
        w.BuildGrid();
        Api.Services = new EngineServices(w);

        NavField field = NavFieldBaker.Bake(w, "fused", 1);
        var origin = new Vector3(-64f, 32f, 26f);
        var goal = new Vector3(320f, -128f, 26f);
        NavDistanceField route = NavDistanceField.Build(field, goal);
        Vector3 fwd = Vector3.Normalize(new Vector3(goal.X - origin.X, goal.Y - origin.Y, 0f));

        var floorRef = new float[NavField.ProbeFloats];
        var upperRef = new float[NavField.UpperProbeFloats];
        field.SampleRing(origin, fwd, floorRef, route, goal);
        field.SampleRingAbove(origin, fwd, upperRef);

        var floorFused = new float[NavField.ProbeFloats];
        var upperFused = new float[NavField.UpperProbeFloats];
        field.SampleRings(origin, fwd, floorFused, upperFused, route, goal, out bool routeValid);

        Assert.True(routeValid);
        for (int i = 0; i < floorRef.Length; i++)
            Assert.Equal(floorRef[i], floorFused[i], 6);
        for (int i = 0; i < upperRef.Length; i++)
            Assert.Equal(upperRef[i], upperFused[i], 6);
    }

    [Fact]
    public void NeuralObservation_PopulatesOrientationPhysExtraAndTacticalSections()
    {
        CollisionWorld world = Room(half: 512f);
        Api.Services = new EngineServices(world);
        Cvars.RegisterDefaults();
        NavField field = NavFieldBaker.Bake(world, "tierb", 1);

        var goal = new Vector3(300f, 0f, 24f); // frame forward = +X (frameYaw = 0 deg)
        NavDistanceField route = NavDistanceField.Build(field, goal);

        var bot = new Player
        {
            Origin = new Vector3(0f, 0f, 24f),
            Velocity = new Vector3(0f, 200f, 0f), // velYaw = +90 deg
            Flags = EntFlags.OnGround,
            GroundNormal = Vector3.Normalize(new Vector3(0.2f, -0.3f, 0.93f)),
            Health = 100f,
            Mins = new Vector3(-16f, -16f, -24f),
            Maxs = new Vector3(16f, 16f, 45f),
        };

        var intent = new MoveIntent
        {
            GoalPos = goal,
            CorridorA = goal,
            CorridorB = goal,
            Urgency = 0.8f,
            Route = route,
            WeaponMovementAllowed = true,
            HullMins = bot.Mins,
            HullMaxs = bot.Maxs,
            EffectiveJumpHeld = true,
            WeaponFireReady = true,
            WeaponSwitchPending = false,
            RouteAgeSeconds = 1.0f,
            DangerDir = new Vector3(0f, -1f, 0f), // pure right (+Y_right = (fy,-fx) = (0,-1)) -> local (0, 1)
            DangerUrgency = 0.75f,
            DangerTimeToImpact = 0.5f,
            GoalVelocity = new Vector3(400f, -200f, 0f),
            StopAtGoal = true,
            WeaponCommitActive = true,
        };

        var obs = new NeuralObservation();
        var buf = new float[NeuralObservation.Size];
        // viewYaw = 90 deg, pitch = -45 deg
        obs.Build(bot, intent, field, features: null, viewAngles: new Vector3(-45f, 90f, 0f),
            now: 1.0f, traceFan: false, dest: buf);

        // orientation (302..306): relViewYaw = 90 deg -> sin=1, cos=0; pitch = -45/90 = -0.5; velYaw-viewYaw = 0 -> sin=0, cos=1
        int o = NeuralObservation.OffOrientation;
        Assert.Equal(1f, buf[o + 0], 4);
        Assert.Equal(0f, buf[o + 1], 4);
        Assert.Equal(-0.5f, buf[o + 2], 4);
        Assert.Equal(0f, buf[o + 3], 4);
        Assert.Equal(1f, buf[o + 4], 4);

        // phys_extra (307..313)
        int pe = NeuralObservation.OffPhysExtra;
        Assert.Equal(bot.GroundNormal.X, buf[pe + 0], 4);
        Assert.Equal(-bot.GroundNormal.Y, buf[pe + 1], 4); // right = (fy, -fx) = (0, -1)
        Assert.Equal(1f, buf[pe + 2]); // EffectiveJumpHeld
        Assert.Equal(1f, buf[pe + 3]); // WeaponFireReady
        Assert.Equal(0f, buf[pe + 4]); // WeaponSwitchPending
        Assert.Equal(1f, buf[pe + 5]); // routeValid
        Assert.Equal(0.5f, buf[pe + 6], 4); // RouteAgeSeconds / 2

        // tactical (314..321)
        int t = NeuralObservation.OffTactical;
        Assert.Equal(0f, buf[t + 0], 4);
        Assert.Equal(1f, buf[t + 1], 4);
        Assert.Equal(0.75f, buf[t + 2], 4);
        Assert.Equal(0.75f, buf[t + 3], 4); // 1 - 0.5 / 2
        Assert.Equal(1f, buf[t + 4], 4);    // 400 / 400
        Assert.Equal(0.5f, buf[t + 5], 4);  // -(-200) / 400
        Assert.Equal(1f, buf[t + 6]);       // StopAtGoal
        Assert.Equal(1f, buf[t + 7]);       // WeaponCommitActive
    }

    [Fact]
    public void TrainingEnv_CadenceSyncAt64Hz_ConsumesEveryActionExactlyOnce()
    {
        var cfg = new TrainingEnv.Config
        {
            Agents = 4,
            TicksPerStep = 4,
            MaxSteps = 120,
            Stage = CourseGenerator.Stage.Flat,
            Seed = 4242,
            WeaponChance = 0f,
            PermitFlipChance = 0f,
            AimConstraintChance = 0f,
            TraceFan = false,
        };
        TrainingEnv.ExtraCvars["sys_ticrate"] = "0.015625"; // exact 64 Hz
        try
        {
            var env = new TrainingEnv(cfg);
            var obs = new float[cfg.Agents * TrainingEnv.ObservationSize];
            var rew = new float[cfg.Agents];
            var dones = new byte[cfg.Agents];
            var trunc = new byte[cfg.Agents];
            var acts = new float[cfg.Agents * ActionEncoding.Size];
            for (int i = 0; i < cfg.Agents; i++) acts[i * ActionEncoding.Size] = 1f;

            env.Reset(obs);
            Assert.Equal(1f / 64f, env.TickSeconds, 6);

            const int steps = 25;
            for (int s = 0; s < steps; s++)
                env.Step(acts, obs, rew, dones, trunc);

            Assert.Equal(0, env.CadenceMismatches);
            Assert.Equal(steps * cfg.Agents, env.CadenceConsumptions);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("sys_ticrate");
        }
    }

    [Fact]
    public void TrainingEnv_AgentsStartAtValidatedRouteSpawns()
    {
        // Prefer real-map verification when stormkeep is installed; otherwise test generated stage.
        string? dataRoot = null;
        if (TestPaths.HasData && File.Exists(Path.Combine(TestPaths.Data, "maps", "stormkeep.pk3")))
            dataRoot = TestPaths.Data;
        if (dataRoot is null)
        {
            const string parityData = "/home/tasual/.tasual/worktrees/vortexarena/chore-xonotic-parity-review/data";
            if (File.Exists(Path.Combine(parityData, "maps", "stormkeep.pk3"))) dataRoot = parityData;
        }

        var cfg = new TrainingEnv.Config
        {
            Agents = 4,
            TicksPerStep = 4,
            MaxSteps = 200,
            Stage = dataRoot is not null ? CourseGenerator.Stage.RealMaps : CourseGenerator.Stage.Flat,
            Seed = 9009,
            DataRoot = dataRoot ?? "",
            MapList = dataRoot is not null ? "stormkeep" : "",
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[cfg.Agents * TrainingEnv.ObservationSize];
        env.Reset(obs);

        var uniqueSpawns = new HashSet<(int, int)>();
        for (int i = 0; i < cfg.Agents; i++)
        {
            Vector3 expected = env.AgentSpawn(i);
            Vector3 actual = env.AgentOrigin(i);
            float dx = actual.X - expected.X, dy = actual.Y - expected.Y;
            float horizErr = MathF.Sqrt(dx * dx + dy * dy);
            Assert.True(horizErr < 1f, $"agent {i} horizontal spawn drift {horizErr:F2} qu (expected {expected}, got {actual})");
            Assert.True(MathF.Abs(actual.Z - expected.Z) <= 96f,
                $"agent {i} vertical spawn drift {MathF.Abs(actual.Z - expected.Z):F1} qu (expected {expected}, got {actual})");
            uniqueSpawns.Add(((int)MathF.Round(expected.X), (int)MathF.Round(expected.Y)));
        }
        if (dataRoot is not null)
            Assert.True(uniqueSpawns.Count >= 2, "real-map agents should draw and start at distinct validated spawns");
    }

    [Theory]
    [InlineData(128, 2)]
    [InlineData(256, 2)]
    [InlineData(256, 3)]
    public void PolicyNetwork_SimdMatchesScalarReferenceAcrossArchitectures(int hiddenWidth, int hiddenLayers)
    {
        int obsSize = NeuralObservation.Size;
        var mean = new float[obsSize];
        var std = new float[obsSize];
        for (int i = 0; i < obsSize; i++)
        {
            mean[i] = MathF.Sin(i * 0.23f) * 0.5f;
            std[i] = 0.5f + ((i * 7) % 13) * 0.1f;
        }

        PolicyNetwork net = PolicyNetwork.CreateUntrained(
            obsSize, ActionSpace.Size, hiddenWidth: hiddenWidth, hiddenLayers: hiddenLayers,
            seed: 100 + hiddenWidth + hiddenLayers, obsMean: mean, obsStd: std);

        var scratch = new PolicyNetwork.Scratch(net);
        var simdOut = new float[ActionSpace.Size];
        var scalarOut = new float[ActionSpace.Size];

        for (int sample = 0; sample < 4; sample++)
        {
            var obs = new float[obsSize];
            for (int i = 0; i < obsSize; i++)
            {
                obs[i] = sample switch
                {
                    0 => MathF.Sin(i * 0.37f),
                    1 => -1.5f + MathF.Cos(i * 0.19f) * 2.5f,
                    2 => (i % 2 == 0 ? 1f : -1f) * 50f, // exercises +/-10 sigma clamp
                    _ => (i % 3 == 0) ? 0f : MathF.Sin(i * 1.1f) * 4f,
                };
            }

            net.Evaluate(obs, scratch, simdOut);
            net.EvaluateScalarReference(obs, scalarOut);

            for (int k = 0; k < ActionSpace.Size; k++)
            {
                float diff = MathF.Abs(simdOut[k] - scalarOut[k]);
                Assert.True(diff < 1e-5f,
                    $"SIMD vs scalar drift {diff:E2} at arch {hiddenLayers}x{hiddenWidth}, sample {sample}, idx {k}");
            }
        }
    }

    [Fact]
    public void NeuralBotService_BeginMap_RegistersWarpLinksOnBake()
    {
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-512f, -192f, -64f), new Vector3(0f, 192f, 0f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(700f, -192f, -64f), new Vector3(1212f, 192f, 0f), SuperContents.Solid));
        w.BuildGrid();

        var es = new EngineServices(w);
        Api.Services = es;
        Cvars.RegisterDefaults();

        Entity dest = es.EntityTable.Spawn();
        dest.ClassName = "info_notnull";
        dest.TargetName = "svc_pad_dest";
        dest.Origin = new Vector3(860f, 0f, 26f);
        MapMover.IndexRegister(dest);

        Entity pad = es.EntityTable.Spawn();
        pad.ClassName = "trigger_push";
        pad.Origin = new Vector3(-96f, 0f, 8f);
        pad.Mins = new Vector3(-64f, -64f, 0f);
        pad.Maxs = new Vector3(64f, 64f, 48f);
        pad.AbsMin = pad.Origin + pad.Mins;
        pad.AbsMax = pad.Origin + pad.Maxs;
        pad.Target = "svc_pad_dest";
        pad.Height = 180f;
        MapMover.IndexRegister(pad);

        string weightsPath = Path.Combine(Path.GetTempPath(), $"nb-warp-svc-{Guid.NewGuid():N}.vxpw");
        try
        {
            PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size, seed: 5);
            using (FileStream fs = File.Create(weightsPath)) net.Write(fs);

            var svc = new NeuralBotService();
            svc.BeginMap($"warp_svc_test_{Guid.NewGuid():N}", w, es.EntityTable.All, weightsPath, allowBake: true);
            svc.WaitForBake(TimeSpan.FromSeconds(15));

            Assert.True(svc.Ready, $"service should be ready after bake: {svc.StatusLine}");
            Assert.NotNull(svc.Field);

            // Build distance field directly WITHOUT calling RegisterWarps manually: BeginMap must have done it.
            NavDistanceField dist = NavDistanceField.Build(svc.Field!, new Vector3(1088f, 0f, NavDistanceField.OriginAboveFloor));
            Assert.True(dist.IsReachable(new Vector3(-384f, 0f, NavDistanceField.OriginAboveFloor)),
                "BeginMap must register jump-pad/teleporter/warpzone links on baked fields");
        }
        finally
        {
            if (File.Exists(weightsPath)) File.Delete(weightsPath);
        }
    }

    [Fact]
    public void Stage5_WeaponGaps_WideGapIsAtLeast500QuEdgeToEdge()
    {
        int wideGapCases = 0;
        for (int seed = 0; seed < 40; seed++)
        {
            CourseGenerator.Course c = CourseGenerator.Generate(CourseGenerator.Stage.WeaponGaps, seed);
            // Wide-gap courses keep both platforms at Z=0; high-ledge courses place Target at Z=276.
            if (MathF.Abs(c.Target.Z - c.Spawn.Z) > 10f) continue;

            wideGapCases++;
            Assert.Equal(2, c.World.Brushes.Count);
            Brush a = c.World.Brushes[0];
            Brush b = c.World.Brushes[1];

            // Axis-aligned horizontal gap between the two slab bounding boxes.
            float gapX = MathF.Max(0f, MathF.Max(b.Mins.X - a.Maxs.X, a.Mins.X - b.Maxs.X));
            float gapY = MathF.Max(0f, MathF.Max(b.Mins.Y - a.Maxs.Y, a.Mins.Y - b.Maxs.Y));
            float edgeGap = MathF.Sqrt(gapX * gapX + gapY * gapY);

            Assert.True(edgeGap >= 500f,
                $"Stage 5 wide gap seed {seed} edge-to-edge distance is only {edgeGap:F1} qu (expected >= 500 qu)");
        }
        Assert.True(wideGapCases >= 8, $"expected wide-gap cases across 40 seeds, saw only {wideGapCases}");
    }

    [Fact]
    public void TrainingEnv_EvalReset_DoesNotInjectPhantomPrevAction()
    {
        PolicyNetwork policy = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size, seed: 77);
        var cfg = new TrainingEnv.Config
        {
            Agents = 2,
            TicksPerStep = 4,
            MaxSteps = 60,
            Stage = CourseGenerator.Stage.Flat,
            Seed = 7701,
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        env.SetEvalPolicy(policy);
        var obs = new float[cfg.Agents * TrainingEnv.ObservationSize];
        env.Reset(obs);

        // prev_action slice (8 floats) must be all zeros immediately after eval Reset (no phantom Think).
        for (int a = 0; a < cfg.Agents; a++)
        {
            int baseOff = a * TrainingEnv.ObservationSize + NeuralObservation.OffPrevAction;
            for (int k = 0; k < ActionEncoding.Size; k++)
                Assert.Equal(0f, obs[baseOff + k]);
        }
    }

    [Fact]
    public void GameWorld_IsProjectileClass_RecognizesWeaponProjectiles()
    {
        Assert.True(GameWorld.IsProjectileClass("rocket"));
        Assert.True(GameWorld.IsProjectileClass("spike"));
        Assert.True(GameWorld.IsProjectileClass("blasterbolt"));
        Assert.True(GameWorld.IsProjectileClass("grenade"));
        Assert.True(GameWorld.IsProjectileClass("projectile"));
        Assert.True(GameWorld.IsProjectileClass("weapon_proj_custom"));
        Assert.False(GameWorld.IsProjectileClass("info_player_deathmatch"));
        Assert.False(GameWorld.IsProjectileClass("trigger_push"));
    }

    [Fact]
    public void FusedCorridorAndRibbon_MatchesChainedPointAlongRouteBitForBit()
    {
        // Multi-level geometry with a jump pad so both multi-span columns and warp pauses are exercised.
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-512f, -256f, -64f), new Vector3(128f, 256f, 0f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, 96f), new Vector3(128f, 128f, 120f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(512f, -256f, 128f), new Vector3(1152f, 256f, 192f), SuperContents.Solid));
        w.BuildGrid();

        var es = new EngineServices(w);
        Api.Services = es;
        Cvars.RegisterDefaults();

        Entity dest = es.EntityTable.Spawn();
        dest.ClassName = "info_notnull";
        dest.TargetName = "fused_pad_dest";
        dest.Origin = new Vector3(640f, 0f, 218f);
        MapMover.IndexRegister(dest);

        Entity pad = es.EntityTable.Spawn();
        pad.ClassName = "trigger_push";
        pad.Origin = new Vector3(0f, 0f, 8f);
        pad.Mins = new Vector3(-64f, -64f, 0f);
        pad.Maxs = new Vector3(64f, 64f, 48f);
        pad.AbsMin = pad.Origin + pad.Mins;
        pad.AbsMax = pad.Origin + pad.Maxs;
        pad.Target = "fused_pad_dest";
        pad.Height = 160f;
        MapMover.IndexRegister(pad);

        NavField field = NavFieldBaker.Bake(w, "fused_test", 12345UL, es.EntityTable.All);
        var features = new MapFeatures();
        features.Build(es.EntityTable.All);
        NavDistanceField.RegisterWarps(field, features);

        Vector3 goal = new(1024f, 0f, 192f + NavDistanceField.OriginAboveFloor);
        NavDistanceField dist = NavDistanceField.Build(field, goal);

        Vector3[] probes =
        {
            new(-384f, 0f, NavDistanceField.OriginAboveFloor),
            new(-64f, 0f, NavDistanceField.OriginAboveFloor),
            new(0f, 0f, 120f + NavDistanceField.OriginAboveFloor),
            new(640f, 0f, 192f + NavDistanceField.OriginAboveFloor),
            new(2000f, 2000f, 0f), // off-field
        };

        var fusedPts = new Vector3[NeuralObservation.RouteSamples];
        var fusedHaz = new float[NeuralObservation.RouteSamples];
        var ribPts = new Vector3[NeuralObservation.RouteSamples];
        var ribHaz = new float[NeuralObservation.RouteSamples];

        foreach (Vector3 origin in probes)
        {
            dist.SampleCorridorAndRibbon(origin, 320f, NeuralObservation.RouteSpacing,
                fusedPts, fusedHaz, out Vector3 near, out Vector3 far, out float dHere);
            dist.SampleRouteRibbon(origin, NeuralObservation.RouteSpacing, ribPts, ribHaz);

            Vector3 refNear = dist.PointAlongRoute(origin, 320f);
            Vector3 refFar = dist.PointAlongRoute(refNear, 320f);
            Assert.Equal(dist.DistanceAt(origin), dHere);
            Assert.Equal(refNear, near);
            Assert.Equal(refFar, far);

            Vector3 p = origin;
            for (int i = 0; i < NeuralObservation.RouteSamples; i++)
            {
                p = dist.PointAlongRoute(p, NeuralObservation.RouteSpacing);
                float refH = field.TrySampleBelow(p, out FloorSpan s) ? NavField.HazardScore(s) : 0f;
                Assert.Equal(p, fusedPts[i]);
                Assert.Equal(refH, fusedHaz[i]);
                Assert.Equal(p, ribPts[i]);
                Assert.Equal(refH, ribHaz[i]);
            }
        }
    }

    [Fact]
    public void MapFeatures_SpatialBuckets_MatchBruteForceWithTiesAndMovers()
    {
        var w = FlatFloorWorld();
        var es = new EngineServices(w);
        Api.Services = es;
        Cvars.RegisterDefaults();

        var rng = new Random(1337);
        // Spawn > 16 features to engage spatial buckets, plus overlapping ties and a mover.
        for (int i = 0; i < 40; i++)
        {
            Entity e = es.EntityTable.Spawn();
            e.ClassName = (i % 5) switch
            {
                0 => "trigger_push",
                1 => "trigger_teleport",
                2 => "trigger_hurt",
                3 => "func_plat",
                _ => "func_ladder",
            };
            Vector3 pos = i < 6
                ? new Vector3(100f, 100f, 0f) // exact tie cluster
                : new Vector3((float)(rng.NextDouble() * 3200 - 1600), (float)(rng.NextDouble() * 3200 - 1600), 0f);
            e.Origin = pos;
            e.Mins = new Vector3(-48f, -48f, 0f);
            e.Maxs = new Vector3(48f, 48f, 64f);
            e.Pos1 = pos;
            e.Pos2 = pos + new Vector3(0f, 0f, 128f);
            e.Dmg = 50f;
            es.EntityTable.LinkEdict(e);
        }

        var mf = new MapFeatures();
        mf.Build(es.EntityTable.All);
        mf.RefreshState();
        Assert.Equal(40, mf.Count);

        var actual = new float[MapFeatures.ObservationFloats];
        var expected = new float[MapFeatures.ObservationFloats];

        for (int q = 0; q < 25; q++)
        {
            Vector3 origin = q == 0
                ? new Vector3(100f, 100f, 16f) // inside the tie cluster
                : new Vector3((float)(rng.NextDouble() * 3200 - 1600), (float)(rng.NextDouble() * 3200 - 1600), 24f);
            Vector3 fwd = new(MathF.Cos(q * 0.4f), MathF.Sin(q * 0.4f), 0f);

            mf.WriteObservation(origin, fwd, actual);

            // Reference linear scan
            Array.Clear(expected);
            var idxs = new int[MapFeatures.ObservedCount];
            var dists = new float[MapFeatures.ObservedCount];
            Array.Fill(idxs, -1);
            Array.Fill(dists, float.MaxValue);
            float maxSq = MapFeatures.RelevanceRadius * MapFeatures.RelevanceRadius;
            for (int i = 0; i < mf.All.Count; i++)
            {
                float d = mf.All[i].DistanceSquared(origin);
                if (d > maxSq) continue;
                for (int k = 0; k < MapFeatures.ObservedCount; k++)
                {
                    if (d >= dists[k]) continue;
                    for (int j = MapFeatures.ObservedCount - 1; j > k; j--) { dists[j] = dists[j - 1]; idxs[j] = idxs[j - 1]; }
                    dists[k] = d;
                    idxs[k] = i;
                    break;
                }
            }
            float fx = fwd.X, fy = fwd.Y;
            float flen = MathF.Sqrt(fx * fx + fy * fy);
            fx /= flen; fy /= flen;
            for (int k = 0; k < MapFeatures.ObservedCount; k++)
            {
                if (idxs[k] < 0) continue;
                MapFeature f = mf.All[idxs[k]];
                int o = k * MapFeatures.FloatsPerFeature;
                Vector3 dC = f.Centre - origin;
                expected[o++] = Math.Clamp((dC.X * fx + dC.Y * fy) / 512f, -4f, 4f);
                expected[o++] = Math.Clamp((dC.X * fy - dC.Y * fx) / 512f, -4f, 4f);
                expected[o++] = Math.Clamp(dC.Z / 512f, -4f, 4f);
                expected[o++] = MathF.Log(1f + MathF.Sqrt(dists[k])) * 0.2f;
                expected[o + (int)f.Kind] = 1f;
                o += 7;
                Vector3 dE = f.Exit - origin;
                expected[o++] = Math.Clamp((dE.X * fx + dE.Y * fy) / 512f, -4f, 4f);
                expected[o++] = Math.Clamp((dE.X * fy - dE.Y * fx) / 512f, -4f, 4f);
                expected[o++] = Math.Clamp(dE.Z / 512f, -4f, 4f);
                expected[o++] = MathF.Min(f.TransitTime, 8f) * 0.25f;
                expected[o++] = f.Kind == MapFeatureKind.Hurt ? MathF.Min(f.Damage / 100f, 2f) : f.State;
            }

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void TraceService_TestBoxStartSolidAndBatch_MatchIndividualTraceBitForBit()
    {
        var w = new CollisionWorld { UseBih = true };
        w.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(120f, -64f, 0f), new Vector3(184f, 64f, 128f), SuperContents.Solid));
        w.AddBrush(Brush.FromBox(new Vector3(-200f, 140f, 0f), new Vector3(-80f, 220f, 96f), SuperContents.Solid));
        Brush? tri = DarkPlacesPatchCollision.TriangleBrush(
            new Vector3(40f, -80f, 0f), new Vector3(110f, 80f, 96f), new Vector3(40f, 80f, 0f),
            SuperContents.Solid, 0, "textures/test");
        if (tri is not null) w.AddBrush(tri);
        w.BuildBroadphase();

        var es = new EngineServices(w);
        es.TraceImpl.DarkPlacesArithmetic = true;
        Entity blocker = es.EntityTable.Spawn();
        blocker.Solid = Solid.BBox;
        es.EntityTable.SetSize(blocker, new Vector3(-16, -16, -24), new Vector3(16, 16, 45));
        es.EntityTable.SetOrigin(blocker, new Vector3(0f, 120f, 24f));

        Entity mover = es.EntityTable.Spawn();
        mover.Solid = Solid.SlideBox;
        Vector3 mins = new(-16f, -16f, -24f), maxs = new(16f, 16f, 45f);

        Vector3[] positions =
        {
            new(0f, 0f, 24f),
            new(120f, 0f, 24f),   // embedded in wall
            new(150f, 0f, 24f),   // deep inside wall
            new(-140f, 180f, 24f), // inside second brush
            new(0f, 0f, 100f),    // clear
        };
        foreach (Vector3 pos in positions)
        {
            bool fast = es.TraceImpl.TestBoxStartSolid(pos, mins, maxs, MoveFilter.NoMonsters, mover);
            bool exact = es.TraceImpl.Trace(pos, mins, maxs, pos, MoveFilter.NoMonsters, mover).StartSolid;
            Assert.Equal(exact, fast);
        }

        Vector3 eye = new(0f, 0f, 32f);
        Vector3[] ends =
        {
            eye + new Vector3(224f, 0f, 0f),
            eye + new Vector3(0f, 224f, 0f),
            eye + new Vector3(-224f, 160f, 0f),
            eye + new Vector3(0f, -224f, 0f),
            eye + new Vector3(150f, 150f, -100f),
            eye + new Vector3(140f, 0f, -180f),
        };
        var batchFracs = new float[ends.Length];
        var batchNormZ = new float[ends.Length];
        Vector3 fanMins = new(mins.X * 0.6f, mins.Y * 0.6f, mins.Z * 0.5f);
        Vector3 fanMaxs = new(maxs.X * 0.6f, maxs.Y * 0.6f, maxs.Z * 0.5f);
        es.TraceImpl.TraceBatchFromOrigin(eye, fanMins, fanMaxs, ends, MoveFilter.Normal, mover, batchFracs, batchNormZ);

        for (int i = 0; i < ends.Length; i++)
        {
            TraceResult tr = es.TraceImpl.Trace(eye, fanMins, fanMaxs, ends[i], MoveFilter.Normal, mover);
            Assert.Equal(tr.Fraction, batchFracs[i]);
            Assert.Equal(tr.Fraction >= 1f ? 0f : tr.PlaneNormal.Z, batchNormZ[i]);
        }
    }

    [Fact]
    public void Stage5_AggressiveFireRespawnStorm_NoEntityLeakOrCadenceMismatch()
    {
        var cfg = new TrainingEnv.Config
        {
            Agents = 16,
            TicksPerStep = 4,
            MaxSteps = 900,
            Stage = CourseGenerator.Stage.WeaponGaps,
            Seed = 505,
            WeaponChance = 1f,
            TraceFan = true,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[cfg.Agents * TrainingEnv.ObservationSize];
        var rew = new float[cfg.Agents];
        var dones = new byte[cfg.Agents];
        var trunc = new byte[cfg.Agents];
        var acts = new float[cfg.Agents * ActionEncoding.Size];
        var rng = new Random(42);

        env.Reset(obs);
        int totalDones = 0;
        // With Wave 7 F1 physically isolated lanes (zero peer blast kills) and F6 slot-gated fire,
        // run 280 steps to drive a high-rate O5 void/self-damage respawn storm without peer interference.
        for (int s = 0; s < 280; s++)
        {
            for (int i = 0; i < cfg.Agents; i++)
            {
                int o = i * ActionEncoding.Size;
                acts[o + 0] = rng.Next(0, 9);
                acts[o + 1] = rng.Next(0, 2);
                acts[o + 2] = 0f;
                acts[o + 3] = rng.NextDouble() < 0.5 ? 1f : 0f;
                acts[o + 4] = rng.NextDouble() < 0.2 ? 1f : 0f;
                acts[o + 5] = rng.Next(1, 4);
                acts[o + 6] = (float)(rng.NextDouble() * 2.0 - 1.0);
                acts[o + 7] = (float)(rng.NextDouble() * 1.6 - 0.3);
            }
            env.Step(acts, obs, rew, dones, trunc);
            for (int i = 0; i < cfg.Agents; i++) totalDones += dones[i];
            if (env.AllDone()) env.Reset(obs);
        }

        Assert.Equal(0, env.CadenceMismatches);
        Assert.True(totalDones > 50, $"expected frequent O5 void respawns, saw {totalDones}");
        // Verify no weapon-drop entity pileup occurred in the entity table.
        int droppedWeapons = 0;
        foreach (Entity e in Api.Entities.All!)
            if (!e.IsFreed && e.ClassName.StartsWith("weapon_", StringComparison.Ordinal))
                droppedWeapons++;
        Assert.Equal(0, droppedWeapons);
    }

    [Fact]
    public void TrainingEnv_48Agents_MaintainsExactCadencePast2Point5Seconds()
    {
        var cfg = new TrainingEnv.Config
        {
            Agents = 48,
            TicksPerStep = 4,
            MaxSteps = 900,
            Stage = CourseGenerator.Stage.Flat,
            Seed = 4800,
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[cfg.Agents * TrainingEnv.ObservationSize];
        var rew = new float[cfg.Agents];
        var dones = new byte[cfg.Agents];
        var trunc = new byte[cfg.Agents];
        var acts = new float[cfg.Agents * ActionEncoding.Size];
        env.Reset(obs);

        // 60 steps x 4 ticks at 64-72 Hz crosses t = 2.5s where BotPopulation.FixCount previously disconnected agents >= 32.
        for (int s = 0; s < 60; s++)
        {
            for (int i = 0; i < cfg.Agents; i++) acts[i * ActionEncoding.Size] = 1f;
            env.Step(acts, obs, rew, dones, trunc);
            if (env.AllDone()) env.Reset(obs);
        }

        Assert.Equal(0, env.CadenceMismatches);
        Assert.True(env.CadenceConsumptions >= 48 * 50);
    }

    private static CollisionWorld FlatFloorWorld()
    {
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-2048f, -2048f, -64f), new Vector3(2048f, 2048f, 0f), SuperContents.Solid));
        w.BuildGrid();
        return w;
    }

    // =============================================================================================
    // Wave 7 deterministic combat tests (C1–C6), F1 isolation, F2 scheduling, and F9 settle guard
    // =============================================================================================

    private static (GameWorld World, Player Bot, BotBrain Brain, NavField Field, NavDistanceField Dist)
        CreateLiveNeuralCombatArena(Vector3 botSpawn, Vector3 goalPos, CollisionWorld? customCollision = null,
            string gameType = "dm", int seed = 777)
    {
        CollisionWorld col = customCollision ?? FlatFloorWorld();
        var dicts = new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", botSpawn),
        };
        var world = new GameWorld(col, dicts) { MapName = "w7combat" };
        world.Boot(gameType, applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural", "0");
            cv.Set("g_warmup", "0");
            cv.Set("g_start_delay", "0");
            cv.Set("g_spawnshieldtime", "0");
            cv.Set("timelimit", "0");
            cv.Set("fraglimit", "0");
            cv.Set("bot_join_empty", "1");
            cv.Set("bot_ignore_bots", "0");
            cv.Set("bot_ai_enemydetectioninterval", "0.1");
            cv.Set("bot_nofire", "0");
            cv.Set("skill", "10");
            cv.Set("bot_neural_expert_aim_ownership", "1");
            cv.Set("bot_neural_settle_guard", "1");
            cv.Set("bot_neural_ticks_per_think", "4");
        });
        NotificationSystem.WarmupStage = false;
        VortexArena.Common.Gameplay.Scoring.GameScores.GameStopped = false;

        NavField field = NavFieldBaker.Bake(col, "w7combat", (ulong)seed);
        var features = new MapFeatures();
        features.Build(world.Services.EntityTable.All);
        NavDistanceField dist = NavDistanceField.Build(field, goalPos);
        PolicyNetwork net = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size, seed: seed);
        world.Bots.Neural = NeuralBotService.ForPreparedMap(net, field, features, "w7combat");
        world.Bots.TrainingMode = true;
        Cvars.Set("bot_neural", "1");

        Player bot = world.Clients.ClientConnect(isBot: true, netName: "w7bot").Player;
        BotBrain brain = world.Bots.BrainOf(bot)!;
        for (int t = 0; t < 2; t++) world.Frame(SimulationLoop.TicRate);
        Assert.NotNull(brain.Locomotor);

        bot.Origin = botSpawn;
        bot.OldOrigin = botSpawn;
        bot.Velocity = Vector3.Zero;
        bot.Flags |= EntFlags.OnGround;
        bot.SpawnShieldExpire = 0f;
        bot.Angles = Vector3.Zero;
        bot.ViewAngles = Vector3.Zero;
        brain.Aim.ViewAngles = Vector3.Zero;
        brain.Aim.Reset(world.Time);
        brain.ResetForNewEpisode(world.Time);
        brain.Locomotor!.UseExternalAction = true;
        brain.Locomotor.SnapGoal(goalPos);
        world.ServerServices.ServerEntities.LinkPlayer(bot);

        return (world, bot, brain, field, dist);
    }

    private static void GiveWeapons(Player p, params string[] names)
    {
        p.OwnedWeaponSet.Clear();
        for (int i = 0; i < names.Length; i++)
        {
            if (Weapons.ByName(names[i]) is not { } w) continue;
            p.OwnedWeaponSet.Add(w);
            if (w.AmmoType != ResourceType.None)
                p.SetResource(w.AmmoType, 200f);
        }
        if (names.Length > 0 && Weapons.ByName(names[0]) is { } first)
        {
            Inventory.SwitchWeapon(p, first);
            WeaponSlotState st = p.WeaponState(new WeaponSlot(0));
            st.CurrentWeaponId = first.RegistryId;
            st.SwitchWeaponId = first.RegistryId;
            st.SwitchingWeaponId = first.RegistryId;
            st.State = WeaponFireState.Ready;
            st.AttackFinished = 0f;
            st.Reloading = false;
        }
    }

    private static float AngleDiffDeg(float a, float b)
    {
        float d = (a - b) % 360f;
        if (d > 180f) d -= 360f;
        if (d < -180f) d += 360f;
        return MathF.Abs(d);
    }

    [Fact]
    public void CombatC1_AdversarialNeuralOutputs_ExpertOwnsCameraAndCombatWeapon()
    {
        Vector3 goal = new(1400f, 0f, 26f);
        var (world, bot, brain, _, dist) = CreateLiveNeuralCombatArena(new Vector3(0f, 0f, 26f), goal, seed: 101);
        try
        {
            // Vortex beats blaster/crylink at mid-range (520 qu) so expert chooses vortex while neural tries blaster!
            GiveWeapons(bot, "vortex", "blaster", "crylink");
            brain.Skill = BotAim.SuperbotSkill + 5f; // exact zero-RNG reference aim

            // Place an enemy at +90 deg left (+Y) so expert aim diverges sharply from neural's +X traversal.
            Player enemy = world.Clients.ClientConnect(isBot: true, netName: "c1_enemy").Player;
            BotBrain enemyBrain = world.Bots.BrainOf(enemy)!;
            enemyBrain.CustomController = (_, dt, _) => new MovementInput { FrameTime = dt };
            enemy.Origin = new Vector3(0f, 520f, 26f);
            enemy.OldOrigin = enemy.Origin;
            enemy.Health = 500f;
            enemy.MaxHealth = 500f;
            world.ServerServices.ServerEntities.LinkPlayer(enemy);

            brain.ScenarioDestinationProvider = intent =>
            {
                intent.GoalPos = goal;
                intent.Route = dist;
                intent.CorridorA = dist.PointAlongRoute(bot.Origin, 320f);
                intent.CorridorB = dist.PointAlongRoute(intent.CorridorA, 320f);
                intent.Urgency = 1f;
                intent.ArrivalMode = ArrivalSemantic.PassThrough;
                return intent;
            };

            // Feed maximally adversarial neural outputs: max yaw/pitch spin, both attacks, select blaster, move +X.
            brain.Locomotor!.PendingExternalAction = new NeuralAction
            {
                MoveForward = 1f,
                MoveRight = 0f,
                YawDelta = -NeuralAction.MaxYawRate,
                PitchDelta = NeuralAction.MaxPitchRate,
                Attack1 = true,
                Attack2 = true,
                WeaponSelect = 0, // blaster (must be masked; expert keeps vortex)
            };

            // Run 16 ticks, capture bot & enemy positions right before think tick 16 (0, 4, 8, 12, 16), then step tick 16.
            for (int t = 0; t < 16; t++)
                world.Frame(SimulationLoop.TicRate);
            Vector3 originAtThink = bot.Origin;
            Vector3 enemyCenter = (enemy.AbsMin != enemy.AbsMax)
                ? (enemy.AbsMin + enemy.AbsMax) * 0.5f
                : enemy.Origin + enemy.ViewOfs;
            world.Frame(SimulationLoop.TicRate);

            Assert.Equal(NeuralControlMode.CombatTracking, brain.LastControlMode);
            Assert.Same(enemy, bot.Enemy);

            // Expected exact expert angle computed from exact positions on think tick 16.
            Vector3 expectedDir = QMath.Normalize(enemyCenter - (originAtThink + brain.Aim.ViewOffset));
            Vector3 expectedAng = QMath.VecToAngles(expectedDir);
            if (expectedAng.X >= 180f) expectedAng.X -= 360f;
            expectedAng.X = Math.Clamp(-expectedAng.X, -90f, 90f);

            Assert.True(AngleDiffDeg(bot.ViewAngles.Y, expectedAng.Y) < 0.01f,
                $"expected expert yaw {expectedAng.Y:F3}, got {bot.ViewAngles.Y:F3}");
            Assert.True(AngleDiffDeg(bot.ViewAngles.X, expectedAng.X) < 0.01f,
                $"expected expert pitch {expectedAng.X:F3}, got {bot.ViewAngles.X:F3}");

            // Neural weapon select (blaster) must be masked; expert combat weapon (vortex) stays selected.
            Assert.Equal("vortex", brain.ChosenWeapon?.NetName);
            Assert.Equal("vortex", Inventory.CurrentWeapon(bot)?.NetName);
            Assert.Equal(0f, brain.Locomotor.LastAction.YawDelta);
            Assert.Equal(0f, brain.Locomotor.LastAction.PitchDelta);
            Assert.Equal(-1, brain.Locomotor.LastAction.WeaponSelect);
            Assert.Equal(0, brain.Locomotor.RawRequestedAction.WeaponSelect);

            // Neural locomotion must still advance along +X while expert tracks +Y!
            Assert.True(bot.Origin.X > 40f, $"expected forward locomotion while tracking off-axis, X={bot.Origin.X:F1}");

            // Verify legacy switch bot_neural_expert_aim_ownership=0 restores neural mouse control cleanly.
            Cvars.Set("bot_neural_expert_aim_ownership", "0");
            float yawBeforeLegacy = bot.ViewAngles.Y;
            for (int t = 0; t < 4; t++) world.Frame(SimulationLoop.TicRate);
            Assert.True(AngleDiffDeg(bot.ViewAngles.Y, yawBeforeLegacy) > 5f,
                "legacy switch bot_neural_expert_aim_ownership=0 should allow neural yaw delta");
        }
        finally
        {
            Cvars.Set("bot_neural_expert_aim_ownership", "1");
            world.Shutdown();
        }
    }

    [Fact]
    public void CombatC2_ProjectionInvariance_360DegreeSweepBelow0Point01Deg()
    {
        const float maxSpeed = 360f;
        float[] frameAngles = { 0f, 37f, 123.5f, 241.25f };

        foreach (float fDeg in frameAngles)
        {
            float fRad = fDeg * (MathF.PI / 180f);
            var frame = new Vector3(MathF.Cos(fRad), MathF.Sin(fRad), 0f);
            var frameRight = new Vector3(frame.Y, -frame.X, 0f);

            for (int cat = 0; cat < ActionEncoding.MoveTable.Length; cat++)
            {
                (float fwd, float right) = ActionEncoding.MoveTable[cat];
                var action = new NeuralAction { MoveForward = fwd, MoveRight = right, WeaponSelect = -1 };
                Vector3 expectedWorld = frame * fwd + frameRight * right;

                for (int yawDeg = 0; yawDeg < 360; yawDeg += 5)
                {
                    Vector3 mv = ActionSpace.ToMoveValues(action, frame, yawDeg, maxSpeed);

                    if (cat == 0)
                    {
                        Assert.Equal(0f, mv.Length(), 4);
                        continue;
                    }

                    QMath.AngleVectors(new Vector3(0f, yawDeg, 0f), out Vector3 vf, out Vector3 vr, out _);
                    Vector3 reconstructed = vf * mv.X + vr * mv.Y;
                    float expectedMag = expectedWorld.Length() * maxSpeed;
                    Assert.InRange(reconstructed.Length(), expectedMag - 0.05f, expectedMag + 0.05f);

                    // Use double-precision atan2(cross, dot) rather than float32 Acos(dot) which quantizes
                    // 1-ULP below 1.0f directly to 0.0198 deg.
                    double dot = (double)expectedWorld.X * reconstructed.X + (double)expectedWorld.Y * reconstructed.Y;
                    double cross = Math.Abs((double)expectedWorld.X * reconstructed.Y - (double)expectedWorld.Y * reconstructed.X);
                    double errDeg = Math.Atan2(cross, dot) * (180.0 / Math.PI);
                    Assert.True(errDeg < 0.01,
                        $"frame={fDeg} cat={cat} yaw={yawDeg}: angular error {errDeg:F5} deg >= 0.01 deg");
                }
            }
        }
    }

    [Theory]
    [InlineData("vortex", false)]      // hitscan vs stationary
    [InlineData("machinegun", true)]   // hitscan vs crossing
    [InlineData("blaster", false)]     // projectile vs stationary
    [InlineData("devastator", true)]   // projectile vs crossing
    [InlineData("mortar", false)]      // lobbed ballistic vs stationary
    public void CombatC3_ActualFiring_HitscanProjectileAndLobbed(string weaponName, bool crossing)
    {
        Vector3 start = new(-600f, 0f, 26f);
        Vector3 goal = new(1200f, 0f, 26f);
        var (world, bot, brain, _, dist) = CreateLiveNeuralCombatArena(start, goal, seed: 303);

        int shotsFired = 0;
        int hitsRegistered = 0;
        float damageRegistered = 0f;
        bot.HitPlotShot = (_, _) => shotsFired++;
        WeaponAccuracyEvents.AccuracyAddHandler handler = (attacker, _, _, hit, real) =>
        {
            if (!ReferenceEquals(attacker, bot)) return;
            if (hit > 0f) hitsRegistered++;
            if (real > 0f) damageRegistered += real;
        };
        WeaponAccuracyEvents.Added += handler;
        try
        {
            GiveWeapons(bot, weaponName);
            brain.Skill = BotAim.SuperbotSkill + 5f;

            Player enemy = world.Clients.ClientConnect(isBot: true, netName: "c3_dummy").Player;
            enemy.SpawnShieldExpire = 0f;
            BotBrain enemyBrain = world.Bots.BrainOf(enemy)!;
            float t0 = world.Time;
            enemyBrain.CustomController = (_, dt, now) =>
            {
                if (!crossing) return new MovementInput { FrameTime = dt };
                float dir = ((int)((now - t0) / 0.8f) & 1) == 0 ? 1f : -1f;
                return new MovementInput { FrameTime = dt, MoveValues = new Vector3(0f, dir * 200f, 0f) };
            };
            enemy.Origin = new Vector3(-200f, 260f, 26f);
            enemy.OldOrigin = enemy.Origin;
            enemy.Health = 500f;
            enemy.MaxHealth = 500f;
            world.ServerServices.ServerEntities.LinkPlayer(enemy);

            brain.ScenarioDestinationProvider = intent =>
            {
                intent.GoalPos = goal;
                intent.Route = dist;
                intent.CorridorA = dist.PointAlongRoute(bot.Origin, 320f);
                intent.CorridorB = dist.PointAlongRoute(intent.CorridorA, 320f);
                intent.Urgency = 1f;
                intent.ArrivalMode = ArrivalSemantic.PassThrough;
                return intent;
            };
            brain.Locomotor!.PendingExternalAction = new NeuralAction { MoveForward = 1f, WeaponSelect = -1 };

            for (int t = 0; t < 96; t++)
                world.Frame(SimulationLoop.TicRate);

            Assert.True(shotsFired > 0, $"{weaponName} (crossing={crossing}): expected accepted shots > 0");
            Assert.True(hitsRegistered > 0 || damageRegistered > 0f || enemy.Health < 500f,
                $"{weaponName} (crossing={crossing}): expected real hit/damage (shots={shotsFired}, hp={enemy.Health:F1})");
            Assert.True((bot.Origin - start).Length() > 100f,
                $"{weaponName}: bot must keep traversing while firing (moved={(bot.Origin - start).Length():F1} qu)");
        }
        finally
        {
            WeaponAccuracyEvents.Added -= handler;
            world.Shutdown();
        }
    }

    [Fact]
    public void CombatC4_WeaponCommitmentHandoff_PreemptsCommitAndPreventsOutgoingShot()
    {
        Vector3 goal = new(1400f, 0f, 26f);
        var (world, bot, brain, _, dist) = CreateLiveNeuralCombatArena(new Vector3(0f, 0f, 26f), goal, seed: 404);

        var firedAfterAcquisition = new List<string>();
        bool enemyAcquired = false;
        bot.HitPlotShot = (_, wep) =>
        {
            if (enemyAcquired && wep is not null)
                firedAfterAcquisition.Add(wep.NetName);
        };
        try
        {
            // Step 1: Verify genuine switch starts commit, and holding already-equipped blaster does NOT refresh it!
            GiveWeapons(bot, "blaster");
            brain.Skill = BotAim.SuperbotSkill + 5f;
            brain.ScenarioDestinationProvider = intent =>
            {
                intent.GoalPos = goal;
                intent.Route = dist;
                intent.CorridorA = dist.PointAlongRoute(bot.Origin, 320f);
                intent.CorridorB = dist.PointAlongRoute(intent.CorridorA, 320f);
                intent.Urgency = 1f;
                intent.ArrivalMode = ArrivalSemantic.PassThrough;
                return intent;
            };

            // Add crylink as starting held weapon, request switch to blaster -> starts 0.45 s commit.
            GiveWeapons(bot, "crylink", "blaster");
            brain.Locomotor!.PendingExternalAction = new NeuralAction { MoveForward = 1f, WeaponSelect = 0 };
            world.Frame(SimulationLoop.TicRate);
            Assert.True(brain.IsWeaponCommitActive(world.Time), "genuine movement-weapon switch must start commit");
            Assert.Equal("blaster", Inventory.CurrentWeapon(bot)?.NetName);

            // Keep ONLY blaster owned while continuing to send WeaponSelect=0 (no attack) past 0.45 s (40 ticks):
            // commit MUST expire rather than being refreshed endlessly on an already-held weapon (F6)!
            bot.OwnedWeaponSet.Clear();
            bot.OwnedWeaponSet.Add(Weapons.ByName("blaster")!);
            for (int t = 0; t < 40; t++) world.Frame(SimulationLoop.TicRate);
            Assert.Equal("blaster", BotBrain.ActualEquippedWeapon(bot)?.NetName);
            Assert.False(brain.IsWeaponCommitActive(world.Time),
                "holding an already-equipped movement weapon without a new maneuver must not refresh commit forever");

            // Step 2: Now give both Vortex + Blaster, start a fresh commit to Blaster, then acquire enemy mid-commit!
            GiveWeapons(bot, "vortex", "blaster");
            brain.Locomotor.PendingExternalAction = new NeuralAction
            {
                MoveForward = 1f,
                WeaponSelect = 0, // blaster
                Attack1 = true,
            };
            // Step one full 4-tick neural interval so the think fires regardless of cadence phase.
            for (int t = 0; t < 4; t++) world.Frame(SimulationLoop.TicRate);
            Assert.True(brain.IsWeaponCommitActive(world.Time));

            // Immediately spawn enemy at far range (950 qu, Vortex priority over Blaster) while neural keeps
            // outputting Attack1=true and WeaponSelect=0!
            Player enemy = world.Clients.ClientConnect(isBot: true, netName: "c4_enemy").Player;
            enemy.SpawnShieldExpire = 0f;
            BotBrain enemyBrain = world.Bots.BrainOf(enemy)!;
            enemyBrain.CustomController = (_, dt, _) => new MovementInput { FrameTime = dt };
            enemy.Origin = new Vector3(950f, 0f, 26f);
            enemy.OldOrigin = enemy.Origin;
            enemy.Health = 500f;
            enemy.MaxHealth = 500f;
            world.ServerServices.ServerEntities.LinkPlayer(enemy);

            bool preemptedWhileCommitActive = false;
            for (int t = 0; t < 48; t++)
            {
                bool wasCommitted = brain.IsWeaponCommitActive(world.Time);
                world.Frame(SimulationLoop.TicRate);
                if (!enemyAcquired && ReferenceEquals(bot.Enemy, enemy))
                {
                    enemyAcquired = true;
                    preemptedWhileCommitActive = wasCommitted && !brain.IsWeaponCommitActive(world.Time);
                }
            }

            // Combat claim must cancel commitment immediately and reclaim Vortex with ZERO unintended Blaster shots.
            Assert.True(enemyAcquired, "enemy should be acquired during handoff");
            Assert.True(preemptedWhileCommitActive, "enemy acquisition must cancel active movement-weapon commit immediately");
            Assert.False(brain.IsWeaponCommitActive(world.Time));
            Assert.Equal("vortex", brain.ChosenWeapon?.NetName);
            Assert.Equal("vortex", BotBrain.ActualEquippedWeapon(bot)?.NetName);
            Assert.DoesNotContain("blaster", firedAfterAcquisition);
        }
        finally
        {
            bot.HitPlotShot = null;
            world.Shutdown();
        }
    }

    [Fact]
    public void CombatC5_FireVetoes_BlockedLosTeammateLowVitalityNoFireAndIndependentPlayers()
    {
        // Build arena with an opaque wall at X=300 between bot (X=0) and occluded enemy (X=600).
        var col = FlatFloorWorld();
        col.AddBrush(Brush.FromBox(new Vector3(280f, -256f, 0f), new Vector3(320f, 256f, 256f), SuperContents.Solid));
        col.BuildGrid();

        Vector3 goal = new(-800f, 0f, 26f);
        var (world, bot, brain, _, dist) = CreateLiveNeuralCombatArena(new Vector3(0f, 0f, 26f), goal, col, seed: 505);

        int shots = 0;
        bot.HitPlotShot = (_, _) => shots++;
        try
        {
            GiveWeapons(bot, "vortex", "blaster");
            brain.Skill = BotAim.SuperbotSkill + 5f;
            brain.ScenarioDestinationProvider = intent =>
            {
                intent.GoalPos = goal;
                intent.Route = dist;
                intent.CorridorA = goal;
                intent.CorridorB = goal;
                intent.Urgency = 1f;
                intent.ArrivalMode = ArrivalSemantic.PassThrough;
                return intent;
            };

            // 1. Blocked LOS: wall sits between bot and enemy -> must not fire.
            Player enemy = world.Clients.ClientConnect(isBot: true, netName: "c5_enemy").Player;
            world.Bots.BrainOf(enemy)!.CustomController = (_, dt, _) => new MovementInput { FrameTime = dt };
            enemy.Origin = new Vector3(600f, 0f, 26f);
            enemy.OldOrigin = enemy.Origin;
            enemy.Health = 500f;
            world.ServerServices.ServerEntities.LinkPlayer(enemy);
            bot.Enemy = enemy;
            brain.Locomotor!.PendingExternalAction = new NeuralAction { Attack1 = true, WeaponSelect = -1 };
            for (int t = 0; t < 16; t++) world.Frame(SimulationLoop.TicRate);
            Assert.Equal(0, shots);

            // Move enemy into clear LOS on bot's side of the wall for the remaining veto checks.
            enemy.Origin = new Vector3(-220f, 200f, 26f);
            enemy.OldOrigin = enemy.Origin;
            world.ServerServices.ServerEntities.LinkPlayer(enemy);

            // 2. Teammate veto under teamplay: same team must never be attacked.
            Cvars.Set("teamplay", "1");
            bot.Team = Teams.Red;
            enemy.Team = Teams.Red;
            bot.Enemy = enemy;
            brain.Locomotor.PendingExternalAction = new NeuralAction { Attack1 = false, WeaponSelect = -1 };
            for (int t = 0; t < 16; t++) world.Frame(SimulationLoop.TicRate);
            Assert.Equal(0, shots);
            Cvars.Set("teamplay", "0");
            bot.Team = 0;
            enemy.Team = 0;

            // 3. Low vitality (<= 60 HP+Armor) denies movement weapons even with no enemy.
            bot.Enemy = null;
            enemy.Flags |= EntFlags.NoTarget;
            GiveWeapons(bot, "blaster");
            bot.Health = 40f;
            bot.SetResource(ResourceType.Armor, 0f);
            brain.Locomotor.PendingExternalAction = new NeuralAction { Attack1 = true, Attack2 = true, WeaponSelect = 0 };
            for (int t = 0; t < 16; t++) world.Frame(SimulationLoop.TicRate);
            Assert.Equal(0, shots);

            // 4. bot_nofire=1 must suppress BOTH combat AND movement-weapon Attack1 (final command arbitration!).
            bot.Health = 100f;
            Cvars.Set("bot_nofire", "1");
            brain.Locomotor.PendingExternalAction = new NeuralAction { Attack1 = true, Attack2 = true, WeaponSelect = 0 };
            for (int t = 0; t < 16; t++) world.Frame(SimulationLoop.TicRate);
            Assert.Equal(0, shots);
            Assert.False(brain.LastInput.ButtonAttack1);
            Assert.False(brain.LastInput.ButtonAttack2);
            Cvars.Set("bot_nofire", "0");

            // 5. _independent_players=1 must suppress movement-weapon fire at final arbitration!
            Cvars.Set("_independent_players", "1");
            brain.Locomotor.PendingExternalAction = new NeuralAction { Attack1 = true, Attack2 = true, WeaponSelect = 0 };
            for (int t = 0; t < 16; t++) world.Frame(SimulationLoop.TicRate);
            Assert.Equal(0, shots);
            Assert.False(brain.LastInput.ButtonAttack1);
            Assert.False(brain.LastInput.ButtonAttack2);
            Cvars.Set("_independent_players", "0");
        }
        finally
        {
            Cvars.Set("teamplay", "0");
            Cvars.Set("bot_nofire", "0");
            Cvars.Set("_independent_players", "0");
            bot.HitPlotShot = null;
            world.Shutdown();
        }
    }

    [Fact]
    public void CombatC6_DamageShakeAndRecoil_PreservedAcrossThrottledTicksAndRecovers()
    {
        Vector3 start = new(-600f, 0f, 26f);
        Vector3 goal = new(1400f, 0f, 26f);
        var (world, bot, brain, _, dist) = CreateLiveNeuralCombatArena(start, goal, seed: 606);
        try
        {
            GiveWeapons(bot, "vortex");
            Cvars.Set("skill", "4"); // produces strong real DamageSystem view shake
            brain.Skill = 10f;       // high-skill expert BotAim recovers cleanly onto the target

            Player enemy = world.Clients.ClientConnect(isBot: true, netName: "c6_enemy").Player;
            enemy.SpawnShieldExpire = 0f;
            world.Bots.BrainOf(enemy)!.CustomController = (_, dt, _) => new MovementInput { FrameTime = dt };
            enemy.Origin = new Vector3(0f, 360f, 26f);
            enemy.OldOrigin = enemy.Origin;
            enemy.Health = 500f;
            world.ServerServices.ServerEntities.LinkPlayer(enemy);

            brain.ScenarioDestinationProvider = intent =>
            {
                intent.GoalPos = goal;
                intent.Route = dist;
                intent.CorridorA = dist.PointAlongRoute(bot.Origin, 320f);
                intent.CorridorB = dist.PointAlongRoute(intent.CorridorA, 320f);
                intent.Urgency = 1f;
                intent.ArrivalMode = ArrivalSemantic.PassThrough;
                return intent;
            };
            brain.Locomotor!.PendingExternalAction = new NeuralAction { MoveForward = 1f, WeaponSelect = -1 };

            // Prime first think on tick 0 so ticks 1, 2, 3 are throttled repeat ticks!
            world.Frame(SimulationLoop.TicRate);

            // Inject real damage mid-interval (tick offset 1): DamageSystem perturbs bot.ViewAngles.
            Vector3 beforeDmgView = bot.ViewAngles;
            Combat.Damage(bot, enemy, enemy, 25f, DeathTypes.Generic, bot.Origin, new Vector3(0f, -80f, 0f));
            Vector3 shakenView = bot.ViewAngles;
            Assert.NotEqual(beforeDmgView, shakenView);

            // Tick offset 2 (throttled repeat tick): cached repeat must NOT clobber the damage view shake (F7)!
            world.Frame(SimulationLoop.TicRate);
            Assert.True(AngleDiffDeg(bot.ViewAngles.Y, shakenView.Y) < 0.01f,
                $"throttled repeat tick clobbered damage shake: expected {shakenView.Y:F2}, got {bot.ViewAngles.Y:F2}");

            // Trigger damage at every remaining tick offset (0..3) across subsequent intervals and let bot recover.
            bool observedRecoil = false;
            for (int offset = 0; offset < 4; offset++)
            {
                for (int t = 0; t < 4; t++)
                {
                    if (t == offset)
                    {
                        bot.Health = 100f;
                        Combat.Damage(bot, enemy, enemy, 15f, DeathTypes.Generic, bot.Origin, Vector3.Zero);
                    }
                    world.Frame(SimulationLoop.TicRate);
                    if (bot.PunchAngle.X < -0.01f) observedRecoil = true;
                }
            }

            // Let expert BotAim recover view onto target while locomotion continues toward goal
            // (keep target HP topped up so Vortex hits don't kill the target before the recovery check).
            for (int t = 0; t < 80; t++)
            {
                if (enemy.Health < 200f) enemy.Health = 500f;
                world.Frame(SimulationLoop.TicRate);
                if (bot.PunchAngle.X < -0.01f) observedRecoil = true;
            }

            Vector3 enemyCenter = (enemy.AbsMin != enemy.AbsMax)
                ? (enemy.AbsMin + enemy.AbsMax) * 0.5f
                : enemy.Origin + enemy.ViewOfs;
            Vector3 targetAng = QMath.VecToAngles(QMath.Normalize(enemyCenter - (bot.Origin + brain.Aim.ViewOffset)));
            Assert.True(AngleDiffDeg(bot.ViewAngles.Y, targetAng.Y) < 15f,
                $"expected camera recovery onto enemy, yaw error={AngleDiffDeg(bot.ViewAngles.Y, targetAng.Y):F1} deg " +
                $"(view={bot.ViewAngles.Y:F1}, target={targetAng.Y:F1}, hasEnemy={bot.Enemy is not null}, " +
                $"mode={brain.LastControlMode}, botPos={bot.Origin}, enemyPos={enemy.Origin}, recoil={observedRecoil})");
            Assert.True((bot.Origin - start).Length() > 120f,
                "expected movement continuity through repeated damage intervals");
            Assert.True(observedRecoil, "expected real weapon PunchAngle recoil when firing Vortex");
        }
        finally
        {
            Cvars.Set("skill", "10");
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave7_F1_IsolatedGeneratedLanes_NonOverlappingSpawnsAndIndependentTargets()
    {
        foreach (CourseGenerator.Stage stage in new[]
        {
            CourseGenerator.Stage.WeaponGaps,
            CourseGenerator.Stage.Transits,
            CourseGenerator.Stage.TrickJumps,
        })
        {
            CourseGenerator.Course c = CourseGenerator.GenerateIsolated(stage, seed: 1234, laneCount: 4);
            Assert.Equal(4, c.LaneSpawns.Count);
            Assert.Equal(4, c.LaneTargets.Count);

            for (int i = 0; i < 4; i++)
            {
                for (int j = i + 1; j < 4; j++)
                {
                    float dist = (c.LaneSpawns[i] - c.LaneSpawns[j]).Length();
                    Assert.True(dist >= 560f,
                        $"{stage} isolated lanes {i} and {j} too close: {dist:F1} qu");
                }
            }
        }
    }

    [Fact]
    public void Wave7_F9_SettleGuard_SuppressesJumpsAndMoveWhenSettledAndExitsOnDisplacement()
    {
        Vector3 stopPost = new(0f, 0f, 26f);
        var (world, bot, brain, _, dist) = CreateLiveNeuralCombatArena(stopPost, stopPost, seed: 909);
        try
        {
            GiveWeapons(bot, "blaster");
            ArrivalSemantic mode = ArrivalSemantic.Hold;
            bool stopFlag = true;
            float danger = 0f;
            Vector3 curGoal = stopPost;

            brain.ScenarioDestinationProvider = intent =>
            {
                intent.GoalPos = curGoal;
                intent.Route = dist;
                intent.CorridorA = curGoal;
                intent.CorridorB = curGoal;
                intent.Urgency = mode == ArrivalSemantic.Hold ? 0f : 1f;
                intent.StopAtGoal = stopFlag;
                intent.ArrivalMode = mode;
                intent.DangerUrgency = danger;
                return intent;
            };

            // 1. PassThrough must NEVER engage settle guard even while standing on the goal.
            mode = ArrivalSemantic.PassThrough;
            stopFlag = false;
            brain.Locomotor!.PendingExternalAction = new NeuralAction
            {
                MoveForward = 1f,
                Jump = true,
                YawDelta = 15f,
                WeaponSelect = -1,
            };
            for (int t = 0; t < 24; t++) world.Frame(SimulationLoop.TicRate);
            Assert.False(brain.IsSettleGuardEngaged);
            Assert.Equal(0, brain.SettleGuardInterventions);

            // 2. Switch to Hold on stopPost, clear PassThrough jump latch, and settle calmly for > 0.2 s -> guard engages!
            bot.Origin = new Vector3(stopPost.X, stopPost.Y, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround;
            brain.ResetForNewEpisode(world.Time);
            world.ServerServices.ServerEntities.LinkPlayer(bot);
            mode = ArrivalSemantic.Hold;
            stopFlag = true;
            brain.Locomotor.PendingExternalAction = NeuralAction.Neutral;
            for (int t = 0; t < 28; t++) world.Frame(SimulationLoop.TicRate);
            Assert.True(brain.IsSettleGuardEngaged, "settle guard should engage after 0.2 s stable inside 32 qu");

            // 3. Now feed adversarial jump + full wishmove + spin + weapon attack: guard MUST block all of them!
            Vector3 heldView = bot.ViewAngles;
            long interventionsBefore = brain.SettleGuardInterventions;
            brain.Locomotor.PendingExternalAction = new NeuralAction
            {
                MoveForward = 1f,
                Jump = true,
                YawDelta = NeuralAction.MaxYawRate,
                Attack1 = true,
                WeaponSelect = 0,
            };
            for (int t = 0; t < 16; t++)
            {
                world.Frame(SimulationLoop.TicRate);
                Assert.True(bot.OnGround, "guarded settled bot must have zero takeoffs");
                Assert.Equal(Vector3.Zero, brain.LastInput.MoveValues);
                Assert.False(brain.LastInput.ButtonJump);
                Assert.False(brain.LastInput.ButtonAttack1);
            }
            Assert.True(AngleDiffDeg(bot.ViewAngles.Y, heldView.Y) < 0.01f, "settled hold must keep view steady");
            Assert.True(brain.SettleGuardInterventions > interventionsBefore);

            // 4. Displacement beyond 64 qu must exit the settle guard immediately!
            bot.Origin = stopPost + new Vector3(90f, 0f, 0f);
            bot.OldOrigin = bot.Origin;
            world.ServerServices.ServerEntities.LinkPlayer(bot);
            for (int t = 0; t < 4; t++) world.Frame(SimulationLoop.TicRate);
            Assert.False(brain.IsSettleGuardEngaged, "displacement > 64 qu must exit settle guard immediately");

            // 5. Disabling bot_neural_settle_guard=0 lets raw policy outputs run unguarded.
            Cvars.Set("bot_neural_settle_guard", "0");
            bot.Origin = stopPost;
            bot.Velocity = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround;
            long interventionsDisabled = brain.SettleGuardInterventions;
            for (int t = 0; t < 24; t++) world.Frame(SimulationLoop.TicRate);
            Assert.False(brain.IsSettleGuardEngaged);
            Assert.Equal(interventionsDisabled, brain.SettleGuardInterventions);
        }
        finally
        {
            Cvars.Set("bot_neural_settle_guard", "1");
            world.Shutdown();
        }
    }

    // =============================================================================================
    // Astra Extra audit regression tests (Findings #1, #2, #3, #6, #7, #8)
    // =============================================================================================

    [Fact]
    public void AuditF1_SingleLearnerIsolation_Stages9To12RejectMultiAgentInEnvAndCli()
    {
        CourseGenerator.Stage[] stages =
        {
            CourseGenerator.Stage.CombatTraversal,
            CourseGenerator.Stage.RealCtf,
            CourseGenerator.Stage.WaypointCircuits,
            CourseGenerator.Stage.ArrivalHold,
        };

        foreach (CourseGenerator.Stage stage in stages)
        {
            // 1. TrainingEnv constructor rejects Agents > 1 with clear InvalidOperationException.
            var exCtor = Assert.Throws<InvalidOperationException>(() =>
                new TrainingEnv(new TrainingEnv.Config { Stage = stage, Agents = 2, TraceFan = false }));
            Assert.Contains("Stages 9-12 require --agents 1", exCtor.Message, StringComparison.Ordinal);

            // 2. SetStage rejects switching a multi-agent env onto Stages 9-12.
            var multiEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Stage = CourseGenerator.Stage.Flat,
                Agents = 2,
                TraceFan = false,
            });
            var exSet = Assert.Throws<InvalidOperationException>(() => multiEnv.SetStage(stage));
            Assert.Contains("Stages 9-12 require --agents 1", exSet.Message, StringComparison.Ordinal);

            // 3. Direct Config mutation caught at Reset().
            var mutableCfg = new TrainingEnv.Config
            {
                Stage = CourseGenerator.Stage.Flat,
                Agents = 2,
                TraceFan = false,
            };
            var mutEnv = new TrainingEnv(mutableCfg);
            mutableCfg.Stage = stage;
            var obs = new float[mutableCfg.Agents * TrainingEnv.ObservationSize];
            var exReset = Assert.Throws<InvalidOperationException>(() => mutEnv.Reset(obs));
            Assert.Contains("Stages 9-12 require --agents 1", exReset.Message, StringComparison.Ordinal);

            // 4. Program CLI validation & Main exit code 2 reject --stage 9..12 --agents > 1 (and default 8).
            string stageNum = ((int)stage).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.False(VortexArena.NeuralHost.Program.ValidateCliArgs(
                new[] { "--stage", stageNum, "--agents", "2", "--bench", "10" }, out string? err2));
            Assert.Contains("Stages 9-12 require --agents 1", err2!, StringComparison.Ordinal);
            Assert.Equal(2, VortexArena.NeuralHost.Program.Main(
                new[] { "--stage", stageNum, "--agents", "2", "--bench", "10" }));

            Assert.False(VortexArena.NeuralHost.Program.ValidateCliArgs(
                new[] { "--stage", stageNum, "--bench", "10" }, out string? errDefault));
            Assert.Contains("Stages 9-12 require --agents 1", errDefault!, StringComparison.Ordinal);

            Assert.True(VortexArena.NeuralHost.Program.ValidateCliArgs(
                new[] { "--stage", stageNum, "--agents", "1", "--bench", "10" }, out string? errOk));
            Assert.Null(errOk);
        }
    }

    [Fact]
    public void AuditF2_ResetClearsEnemyAndAimFilter_AndSyntheticAimAlignsWeaponPermit()
    {
        // 1. ResetForNewEpisode ALWAYS clears Bot.Enemy and resets BotAim._filterSeeded (no derivative spike).
        var (world, bot, brain, _, _) = CreateLiveNeuralCombatArena(Vector3.Zero, new Vector3(400f, 0f, 26f), seed: 202);
        try
        {
            Player enemy = world.Clients.ClientConnect(isBot: true, netName: "f2_enemy").Player;
            bot.Enemy = enemy;
            // Seed aim filter on yaw 0 deg, then swing sharply to yaw 90 deg to load non-zero filter derivatives.
            brain.Aim.ComputeDesiredAngles(Vector3.UnitX, skill: 10f, now: 1.0f, hasEnemy: true);
            brain.Aim.ComputeDesiredAngles(Vector3.UnitY, skill: 10f, now: 1.0625f, hasEnemy: true);

            brain.ResetForNewEpisode(now: 1.0625f);
            Assert.Null(bot.Enemy);

            // First sample after ResetForNewEpisode at an opposite bearing must NOT spike from old _f1.._f5.
            Vector3 fresh = brain.Aim.ComputeDesiredAngles(-Vector3.UnitX, skill: 10f, now: 1.0625f, hasEnemy: true);
            float yawErr = AngleDiffDeg(fresh.Y, 180f);
            Assert.True(yawErr < 15f, $"expected clean seeded aim after ResetForNewEpisode, got yaw={fresh.Y:F1} (err={yawErr:F1})");
        }
        finally
        {
            world.Shutdown();
        }

        // 2. Stages 3/4 synthetic AimConstraint aligns obs WeaponPermit (offset 26) with BotBrainNeural execution!
        var cfg = new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 120,
            Stage = CourseGenerator.Stage.Terrain,
            Seed = 303,
            WeaponChance = 1f,
            PermitFlipChance = 0f,
            AimConstraintChance = 1f,
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var act = new float[ActionEncoding.Size];
        env.Reset(obs);

        Assert.Equal(1f, obs[NeuralObservation.OffAim + 3]);
        Assert.Equal(0f, obs[NeuralObservation.OffWeapon + 11]);

        env.Step(act, obs, rew, dones, trunc);
        Assert.Equal(NeuralControlMode.CombatTracking, env.AgentBrain(0).LastControlMode);
        if (dones[0] == 0 && trunc[0] == 0)
        {
            Assert.Equal(1f, obs[NeuralObservation.OffAim + 3]);
            Assert.Equal(0f, obs[NeuralObservation.OffWeapon + 11]);
        }
    }

    [Fact]
    public void AuditF3_SignedPitchConversion_DownwardTargetsAimDownNotCeilingLock()
    {
        // Shared NormalizeSignedAngle helper maps unsigned [0, 360) VecToAngles pitch cleanly to [-180, 180].
        Assert.Equal(-45f, QMath.NormalizeSignedAngle(315f), 4);
        Assert.Equal(45f, -QMath.NormalizeSignedAngle(315f), 4);
        Assert.Equal(-90f, QMath.NormalizeSignedAngle(270f), 4);
        Assert.Equal(90f, QMath.NormalizeSignedAngle(90f), 4);
        Assert.Equal(0f, QMath.NormalizeSignedAngle(360f), 4);
        Assert.Equal(45f, QMath.NormalizeSignedAngle(-315f), 4);

        // Downward 45-degree target direction: VecToAngles returns X=315, which MUST become +45 deg view pitch.
        Vector3 down45 = QMath.Normalize(new Vector3(1f, 0f, -1f));
        Vector3 up45 = QMath.Normalize(new Vector3(1f, 0f, 1f));
        Assert.Equal(315f, QMath.VecToAngles(down45).X, 2);

        // SUPERBOT BotAim.AimAt must aim +45 deg down (NOT -315 or -90 ceiling lock).
        var aim = new BotAim(seed: 11);
        aim.Reset(0f);
        aim.AimAt(down45, Vector3.Zero, skill: BotAim.SuperbotSkill + 1f, dt: 1f / 64f, now: 0.1f,
            maxFireDeviation: 0f, hasEnemy: true);
        Assert.InRange(aim.ViewAngles.X, 44.5f, 45.5f);
        Assert.True(Vector3.Dot(QMath.Forward(aim.ViewAngles), down45) > 0.9999f,
            $"SUPERBOT AimAt forward {QMath.Forward(aim.ViewAngles)} did not match downward target {down45}");

        // SUPERBOT ComputeDesiredAngles matches +45 down and -45 up.
        Vector3 desiredDown = aim.ComputeDesiredAngles(down45, skill: BotAim.SuperbotSkill + 1f, now: 0.2f, hasEnemy: true);
        Assert.InRange(desiredDown.X, 44.5f, 45.5f);
        Vector3 desiredUp = aim.ComputeDesiredAngles(up45, skill: BotAim.SuperbotSkill + 1f, now: 0.3f, hasEnemy: true);
        Assert.InRange(desiredUp.X, -45.5f, -44.5f);

        // Normal skill=10 ComputeDesiredAngles also aims +45 deg down without wrapping to ceiling.
        var aim10 = new BotAim(seed: 12);
        aim10.Reset(0f);
        Vector3 desired10 = aim10.ComputeDesiredAngles(down45, skill: 10f, now: 0.1f, hasEnemy: true);
        Assert.InRange(desired10.X, 40f, 50f);

        // PlaceAtSpawn void rejection check: verify a floating void point fails solid-floor validation!
        var voidCol = new CollisionWorld();
        voidCol.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -64f), new Vector3(128f, 128f, 0f), SuperContents.Solid));
        voidCol.BuildGrid();
        var voidWorld = new GameWorld(voidCol, new[]
        {
            new EntityDict("worldspawn"),
            new EntityDict("info_player_deathmatch", new Vector3(0f, 0f, 26f)),
        }) { MapName = "f3void" };
        voidWorld.Boot("dm");
        try
        {
            Assert.True(TrainingEnv.TryValidatePlayerHullAndFloor(
                new Vector3(0f, 0f, 26f), SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, null, out _));
            Assert.False(TrainingEnv.TryValidatePlayerHullAndFloor(
                new Vector3(2000f, 0f, 26f), SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, null, out _),
                "floating void origin with no floor within 128 qu must be rejected");
        }
        finally
        {
            voidWorld.Shutdown();
        }
    }

    [Fact]
    public void AuditF6_Stage11CheckpointGate_RejectsWallFloorDeltaAndTeleportJump()
    {
        // Arena with a floor and a solid vertical wall at X in [-16, 16], Y in [-512, 512], Z in [0, 256].
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -64f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-16f, -512f, 0f), new Vector3(16f, 512f, 256f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new[] { new EntityDict("worldspawn"), new EntityDict("info_player_deathmatch", new Vector3(-200f, 0f, 26f)) })
        {
            MapName = "f6gate",
        };
        world.Boot("dm");
        try
        {
            // 1. Solid wall between bot and checkpoint (horizontal dist 64 <= 96, same floor) -> REJECTED!
            Vector3 cpBehindWall = new(32f, 0f, 26f);
            ReadOnlySpan<Vector3> wallTrail = stackalloc Vector3[] { new(-32f, 0f, 26f), new(-28f, 0f, 26f) };
            Assert.False(TrainingEnv.DidSweepReachCheckpoint(wallTrail, cpBehindWall, TrainingEnv.ArriveRadius));

            // 2. Floor 64 qu above checkpoint (|dz| = 64 > 48, unobstructed) -> REJECTED!
            Vector3 cpOpen = new(0f, 700f, 26f);
            ReadOnlySpan<Vector3> highFloorTrail = stackalloc Vector3[] { new(-10f, 700f, 90f), new(10f, 700f, 90f) };
            Assert.False(TrainingEnv.DidSweepReachCheckpoint(highFloorTrail, cpOpen, TrainingEnv.ArriveRadius));

            // 3. Teleport/warpzone jump > 256 qu straight across checkpoint -> REJECTED!
            ReadOnlySpan<Vector3> teleportTrail = stackalloc Vector3[] { new(-500f, 700f, 26f), new(500f, 700f, 26f) };
            Assert.False(TrainingEnv.DidSweepReachCheckpoint(teleportTrail, cpOpen, TrainingEnv.ArriveRadius));

            // 4. Clean unobstructed per-tick sweep passing checkpoint on same floor -> ACCEPTED!
            ReadOnlySpan<Vector3> validTrail = stackalloc Vector3[]
            {
                new(-60f, 700f, 26f),
                new(-20f, 700f, 26f),
                new(20f, 700f, 26f),
                new(60f, 700f, 26f),
            };
            Assert.True(TrainingEnv.DidSweepReachCheckpoint(validTrail, cpOpen, TrainingEnv.ArriveRadius));
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void AuditF6_CompositeCrossLegRibbon_Exact200QuSpacingAndTouchRadiusTransition()
    {
        // Flat L-shaped room: (0,0) -> P1=(600,0) -> P2=(600,1200).
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(896f, 1408f, 0f), SuperContents.Solid));
        col.BuildGrid();

        NavField field = NavFieldBaker.Bake(col, "f6ribbon", 606);
        Vector3 p1 = new(600f, 0f, 26f);
        Vector3 p2 = new(600f, 1200f, 26f);
        NavDistanceField leg1 = NavDistanceField.Build(field, p1);
        NavDistanceField leg2 = NavDistanceField.Build(field, p2);

        // 1. Exact 200-qu arc-length interpolation along multi-hop segments (no whole-hop overshoot).
        Vector3 start = new(0f, 0f, 26f);
        var ribbon = new Vector3[NeuralObservation.RouteSamples];
        var hazards = new float[NeuralObservation.RouteSamples];
        leg1.SampleCompositeCorridorAndRibbon(start, leg2, 320f, NeuralObservation.RouteSpacing,
            ribbon, hazards, out Vector3 near, out Vector3 far, out _);

        float d0 = (ribbon[0] - start).Length();
        float d01 = (ribbon[1] - ribbon[0]).Length();
        Assert.InRange(d0, 198f, 202f);
        Assert.InRange(d01, 198f, 202f);
        Assert.InRange((near - start).Length(), 318f, 322f);

        // 2. Starting inside the 96-qu physical touch radius (80 qu from P1, NOT at seed span!):
        // transitions immediately into Leg 2 (+Y) rather than backtracking or stalling at P1's seed span.
        Vector3 atTouchRadius = new(520f, 0f, 26f);
        leg1.SampleCompositeCorridorAndRibbon(atTouchRadius, leg2, 320f, NeuralObservation.RouteSpacing,
            ribbon, hazards, out Vector3 touchNear, out Vector3 touchFar, out _);
        Assert.True(touchNear.Y > 220f, $"expected immediate touch-radius transition into Leg 2 (+Y), got Y={touchNear.Y:F1}");
        Assert.True(touchFar.Y > touchNear.Y + 250f, $"expected far corridor to advance further into Leg 2, got Y={touchFar.Y:F1}");

        // 3. Transit hop (> 480 qu teleporter) continues post-transit ribbon/corridor without breaking.
        var tCol = new CollisionWorld();
        tCol.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -64f), new Vector3(256f, 128f, 0f), SuperContents.Solid));
        tCol.AddBrush(Brush.FromBox(new Vector3(960f, -128f, -64f), new Vector3(2200f, 128f, 0f), SuperContents.Solid));
        tCol.BuildGrid();
        var tWorld = new GameWorld(tCol, new[]
        {
            new EntityDict("worldspawn"),
            new EntityDict("info_player_deathmatch", new Vector3(0f, 0f, 26f)),
            new EntityDict("info_teleport_destination", new Vector3(1056f, 0f, 26f)) { Fields = { ["targetname"] = "t_exit" } },
            new EntityDict("trigger_teleport", new Vector3(128f, 0f, 8f))
            {
                Fields = { ["mins"] = "-48 -48 0", ["maxs"] = "48 48 64", ["target"] = "t_exit" },
            },
        }) { MapName = "f6transit" };
        tWorld.Boot("dm");
        try
        {
            NavField tField = NavFieldBaker.Bake(tCol, "f6transit", 607, tWorld.Services.EntityTable.All);
            var tFeat = new MapFeatures();
            tFeat.Build(tWorld.Services.EntityTable.All, tWorld.Warpzones.Zones);
            NavDistanceField.RegisterWarps(tField, tFeat);
            NavDistanceField tLeg1 = NavDistanceField.Build(tField, new Vector3(1600f, 0f, 26f));
            NavDistanceField tLeg2 = NavDistanceField.Build(tField, new Vector3(2100f, 0f, 26f));
            var tRibbon = new Vector3[NeuralObservation.RouteSamples];
            var tHaz = new float[NeuralObservation.RouteSamples];
            tLeg1.SampleCompositeCorridorAndRibbon(new Vector3(0f, 0f, 26f), tLeg2, 320f, NeuralObservation.RouteSpacing,
                tRibbon, tHaz, out Vector3 tNear, out Vector3 tFar, out float tDist);
            Assert.True(tDist < NavDistanceField.Unreachable, "expected teleporter route to be reachable");
            Assert.True(tNear.X <= 260f, $"expected corridorNear to aim into teleporter entrance, got X={tNear.X:F1}");
            Assert.True(tFar.X >= 1000f, $"expected corridorFar to continue past >480 qu teleporter exit, got X={tFar.X:F1}");
            Assert.True(tRibbon[^1].X >= 1500f, $"expected post-transit ribbon to advance along leg 1/2, got X={tRibbon[^1].X:F1}");
        }
        finally
        {
            tWorld.Shutdown();
        }
    }

    [Fact]
    public void AuditF7_SafeDisplacementProbe_And3DVerticalSettleGuard()
    {
        // 1. Narrow 96x96 pillar surrounded by void: TryFindSafeDisplacementDirection MUST skip (return false).
        var pillarCol = new CollisionWorld();
        pillarCol.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, -64f), new Vector3(48f, 48f, 0f), SuperContents.Solid));
        pillarCol.BuildGrid();
        var pillarWorld = new GameWorld(pillarCol, new[]
        {
            new EntityDict("worldspawn"),
            new EntityDict("info_player_deathmatch", new Vector3(0f, 0f, 26f)),
        }) { MapName = "f7pillar" };
        pillarWorld.Boot("dm");
        try
        {
            var p = new Player
            {
                Origin = new Vector3(0f, 0f, 24f),
                Mins = SpawnSystem.PlayerMins,
                Maxs = SpawnSystem.PlayerMaxs,
            };
            bool found = TrainingEnv.TryFindSafeDisplacementDirection(p, field: null, baseAngle: 0f, out Vector3 safeDir);
            Assert.False(found, $"pillar surrounded by void must skip displacement impulse, got dir={safeDir}");
        }
        finally
        {
            pillarWorld.Shutdown();
        }

        // 2. Ledge with ONE safe walkway along +X only: probe MUST pick +X and never push into void.
        var ledgeCol = new CollisionWorld();
        ledgeCol.AddBrush(Brush.FromBox(new Vector3(-48f, -48f, -64f), new Vector3(260f, 48f, 0f), SuperContents.Solid));
        ledgeCol.BuildGrid();
        var ledgeWorld = new GameWorld(ledgeCol, new[]
        {
            new EntityDict("worldspawn"),
            new EntityDict("info_player_deathmatch", new Vector3(0f, 0f, 26f)),
        }) { MapName = "f7ledge" };
        ledgeWorld.Boot("dm");
        try
        {
            var p = new Player
            {
                Origin = new Vector3(0f, 0f, 24f),
                Mins = SpawnSystem.PlayerMins,
                Maxs = SpawnSystem.PlayerMaxs,
            };
            // Start probing from PI (straight into void -X): must reject void angles and find +X walkway.
            bool found = TrainingEnv.TryFindSafeDisplacementDirection(p, field: null, baseAngle: MathF.PI, out Vector3 safeDir);
            Assert.True(found, "expected probe to find the safe +X walkway");
            Assert.True(safeDir.X > 0.9f && MathF.Abs(safeDir.Y) < 0.2f,
                $"expected safe displacement direction along +X, got {safeDir}");
        }
        finally
        {
            ledgeWorld.Shutdown();
        }

        // 3. 3D vertical floor match in BotBrainNeural.UpdateSettleGuard (dz <= 48 qu required!).
        Vector3 stopPost = new(0f, 0f, 26f);
        var (world, bot, brain, _, dist) = CreateLiveNeuralCombatArena(stopPost, stopPost, seed: 707);
        try
        {
            Vector3 goal = stopPost;
            brain.ScenarioDestinationProvider = intent =>
            {
                intent.GoalPos = goal;
                intent.Route = dist;
                intent.CorridorA = goal;
                intent.CorridorB = goal;
                intent.Urgency = 0f;
                intent.StopAtGoal = true;
                intent.ArrivalMode = ArrivalSemantic.Hold;
                return intent;
            };
            brain.Locomotor!.PendingExternalAction = NeuralAction.Neutral;

            // Goal 200 qu above bot (exact same XY, dz = 200 > 48): settle guard MUST NOT engage!
            goal = new Vector3(0f, 0f, 226f);
            bot.Origin = new Vector3(0f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround;
            world.ServerServices.ServerEntities.LinkPlayer(bot);
            for (int t = 0; t < 28; t++) world.Frame(SimulationLoop.TicRate);
            Assert.False(brain.IsSettleGuardEngaged, "settle guard must NOT engage when goal is 200 qu above");

            // Goal 60 qu above bot (dz = 60 > 48): settle guard MUST NOT engage!
            goal = new Vector3(0f, 0f, 84f);
            for (int t = 0; t < 28; t++) world.Frame(SimulationLoop.TicRate);
            Assert.False(brain.IsSettleGuardEngaged, "settle guard must NOT engage when dz=60 > 48 qu");

            // Goal on same floor (dz = 2 <= 48): settle guard engages cleanly!
            goal = new Vector3(0f, 0f, 26f);
            for (int t = 0; t < 28; t++) world.Frame(SimulationLoop.TicRate);
            Assert.True(brain.IsSettleGuardEngaged, "settle guard should engage on same floor (dz=2 <= 48 qu)");
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void AuditF8_GenerateIsolated_ZeroAabbOverlapAndAtLeast640QuClearance()
    {
        CourseGenerator.Stage[] stages =
        {
            CourseGenerator.Stage.WeaponGaps,
            CourseGenerator.Stage.Transits,
            CourseGenerator.Stage.TrickJumps,
        };
        int[] seeds = { 1, 42, 1234, 9999 };
        int[] laneCounts = { 16, 24 };

        foreach (CourseGenerator.Stage stage in stages)
        {
            foreach (int seed in seeds)
            {
                foreach (int laneCount in laneCounts)
                {
                    if (laneCount == 24 && seed != 42) continue;

                    CourseGenerator.Course c = CourseGenerator.GenerateIsolated(stage, seed, laneCount);
                    Assert.Equal(laneCount, c.LaneSpawns.Count);
                    Assert.Equal(laneCount, c.LaneTargets.Count);
                    Assert.Equal(laneCount, c.LaneBounds.Count);

                    for (int i = 0; i < laneCount; i++)
                    {
                        (Vector3 minI, Vector3 maxI) = c.LaneBounds[i];
                        for (int j = i + 1; j < laneCount; j++)
                        {
                            (Vector3 minJ, Vector3 maxJ) = c.LaneBounds[j];
                            float gapX = MathF.Max(0f, MathF.Max(minI.X - maxJ.X, minJ.X - maxI.X));
                            float gapY = MathF.Max(0f, MathF.Max(minI.Y - maxJ.Y, minJ.Y - maxI.Y));
                            float sep = MathF.Max(gapX, gapY);

                            Assert.True(sep > 0f,
                                $"{stage} seed={seed} n={laneCount}: lanes {i} and {j} AABBs overlap! " +
                                $"[{minI}..{maxI}] vs [{minJ}..{maxJ}]");
                            Assert.True(sep >= 640f,
                                $"{stage} seed={seed} n={laneCount}: lanes {i} and {j} clearance {sep:F1} qu < 640 qu! " +
                                $"gapX={gapX:F1} gapY={gapY:F1}");
                        }
                    }
                }
            }
        }
    }
}
