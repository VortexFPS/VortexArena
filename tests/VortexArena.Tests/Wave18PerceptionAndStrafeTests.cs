using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Math;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Formats.Bsp;
using VortexArena.NeuralHost;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;
using Xunit.Abstractions;

namespace VortexArena.Tests;

/// <summary>
/// Wave 18 VortexArena C# Upgrade Package verification suite:
/// - W18-A1: Canonical <see cref="NavFieldBaker"/> serial (1-worker) vs parallel (3-worker / default) bit-identity
///   while preserving <see cref="NavFieldIo.Version"/> == 4 and Wave 15 F2 / Wave 17 G1 collision bindings.
/// - W18-B: 608-float forward multi-arc landing, clearance &amp; recovery perception (3-way backward-compatible
///   322 / 576 / 608 contracts, exact fingerprint 0xc3e0b62f77802cc3, 0..575 bit-parity, 576-&gt;608 zero-column
///   expansion parity, SIMD latency &amp; 0 B allocations, and training-only safety verifier trigger extension).
/// - W18-C: Velocity-relative pro-strafe wish search hitting 800+ qu/s with smooth human gaze limits,
///   physics-based launch &amp; braking safety envelope, effective jump cancellation across all 4 input paths
///   without suppressing required jumps/pads/transits/weapons, and verified-support-gated speed shaping.
/// </summary>
[Collection("GlobalState")]
public sealed class Wave18PerceptionAndStrafeTests
{
    private const string EvalDataRoot = "/home/tasual/.tasual/scratch/01a2a404fbcc72fd926a/eval_data";

    private readonly ITestOutputHelper _out;

    public Wave18PerceptionAndStrafeTests(ITestOutputHelper output) => _out = output;

    private static string? FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "data", "neural", "policy.vxpw")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    private static string? ResolveTrainingMapDataRoot()
    {
        if (Directory.Exists(Path.Combine(EvalDataRoot, "maps")))
            return EvalDataRoot;
        string? root = FindRepoRoot();
        if (root is not null && Directory.Exists(Path.Combine(root, "data", "maps")))
            return Path.Combine(root, "data");
        return null;
    }

    private static bool MatchesCollisionWorld(NavField f, CollisionWorld w)
        => (bool)typeof(NavField).GetMethod("MatchesCollisionWorld", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f, new object[] { w })!;

    private static bool IsAuthoritativeCollisionWorld(NavField f, CollisionWorld w)
        => (bool)typeof(NavField).GetMethod("IsAuthoritativeCollisionWorld", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(f, new object[] { w })!;

    private static ulong GetLethalHurtBoxesHash(NavField f)
        => (ulong)typeof(NavField).GetProperty("LethalHurtBoxesHash", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(f)!;

    private static int GetLethalHurtBoxesCount(NavField f)
        => ((Array)typeof(NavField).GetField("_lethalHurtBoxes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(f)!).Length;

    private static MoveIntent WithPrecomputedRibbon(MoveIntent intent, Vector3[] pts, float[] haz, float[] extra,
        float dHere = 0f, bool hasDHere = false)
    {
        object boxed = intent;
        typeof(MoveIntent).GetField("PrecomputedRibbonPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, pts);
        typeof(MoveIntent).GetField("PrecomputedRibbonHazards", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, haz);
        typeof(MoveIntent).GetField("PrecomputedRibbonExtra", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, extra);
        if (hasDHere)
        {
            typeof(MoveIntent).GetField("PrecomputedDistanceHere", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, dHere);
            typeof(MoveIntent).GetField("HasPrecomputedDistanceHere", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxed, true);
        }
        return (MoveIntent)boxed;
    }

    private static void ResetWave18Cvars()
    {
        string[] names =
        {
            "bot_neural_traversal_gaze",
            "bot_neural_pro_strafe",
            "bot_neural_speed_drills",
            "bot_neural_traversal_shadow",
            "bot_neural_safety_verifier",
            "bot_neural_failure_replay",
            "bot_neural_world_reuse",
        };
        foreach (string n in names)
        {
            TrainingEnv.ExtraCvars.Remove(n);
            if (Api.Services is not null)
                Cvars.Set(n, n == "bot_neural_world_reuse" ? "4" : "0");
        }
    }

    private static void AssertNavFieldsBitIdentical(NavField a, NavField b, string label)
    {
        Assert.Equal(4, NavFieldIo.Version);
        Assert.Equal(a.Width, b.Width);
        Assert.Equal(a.Height, b.Height);
        Assert.Equal(a.Origin, b.Origin);
        Assert.Equal(a.SpanCount, b.SpanCount);
        Assert.Equal(a.OccupiedColumns, b.OccupiedColumns);

        int diffCols = 0;
        for (int y = 0; y < a.Height; y++)
        {
            for (int x = 0; x < a.Width; x++)
            {
                ReadOnlySpan<FloorSpan> colA = a.Column(x, y);
                ReadOnlySpan<FloorSpan> colB = b.Column(x, y);
                if (colA.Length != colB.Length)
                {
                    diffCols++;
                    continue;
                }
                for (int i = 0; i < colA.Length; i++)
                {
                    if (colA[i].FloorZ != colB[i].FloorZ
                        || colA[i].CeilZ != colB[i].CeilZ
                        || colA[i].SlopeDot != colB[i].SlopeDot
                        || colA[i].Content != colB[i].Content
                        || colA[i].JumpReachMask != colB[i].JumpReachMask)
                    {
                        diffCols++;
                        break;
                    }
                }
            }
        }
        Assert.True(diffCols == 0, $"{label}: found {diffCols} differing columns between serial and parallel bakes");

        using var msA = new MemoryStream();
        using var msB = new MemoryStream();
        NavFieldIo.Write(msA, a);
        NavFieldIo.Write(msB, b);
        Assert.Equal(msA.ToArray(), msB.ToArray());
    }

    // =============================================================================================
    // Track 1 (W18-A1): Canonical NavFieldBaker serial (1-worker) vs parallel (3-worker / default)
    // =============================================================================================

    [Fact]
    public void W18_A1_NavFieldBaker_SerialVsParallel_BitIdentical_SyntheticMultiBrush_AndRealTrainingMap()
    {
        Assert.Equal(4, NavFieldIo.Version);

        // 1. Synthetic multi-brush geometry with stacked walkways, boundary seams, lava, slime, water, sky void,
        //    AND both BIH + DarkPlacesArithmetic=true AND 2D-grid modes + lethal trigger_hurt binding!
        static CollisionWorld BuildMultiBrushWorld(bool useBih, bool dpArith)
        {
            var col = new CollisionWorld { DarkPlacesArithmetic = dpArith };
            // Base floor with an adjacent lava pit, slime trench, water pool, and sky void pit.
            col.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
            // Upper stacked walkway overlapping base floor.
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -96f, 128f), new Vector3(256f, 96f, 160f), SuperContents.Solid));
            // Second high catwalk & pillars sitting on exact 32-qu column boundaries.
            col.AddBrush(Brush.FromBox(new Vector3(-128f, -32f, 288f), new Vector3(128f, 32f, 320f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(-64f, 192f, 0f), new Vector3(64f, 256f, 192f), SuperContents.Solid));
            // Adjacent overlapping step brushes (classic tie-breaking stress case between BIH and 2D grid).
            for (int k = 0; k < 6; k++)
            {
                float x0 = 128f + k * 32f;
                col.AddBrush(Brush.FromBox(new Vector3(x0, -320f, -64f), new Vector3(x0 + 48f, -192f, k * 16f), SuperContents.Solid));
            }
            // Liquids & sky void.
            col.AddBrush(Brush.FromBox(new Vector3(-512f, 256f, -32f), new Vector3(-256f, 512f, 24f), SuperContents.Lava));
            col.AddBrush(Brush.FromBox(new Vector3(256f, 256f, -32f), new Vector3(512f, 512f, 24f), SuperContents.Slime));
            col.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -32f), new Vector3(-256f, -256f, 24f), SuperContents.Water));
            col.AddBrush(Brush.FromBox(new Vector3(512f, -512f, -256f), new Vector3(768f, 512f, -192f), SuperContents.Solid | SuperContents.Sky));

            col.UseBih = useBih;
            col.BuildBroadphase();
            return col;
        }

        var entities = new List<Entity>
        {
            new()
            {
                ClassName = "trigger_hurt",
                Dmg = 1000f,
                AbsMin = new Vector3(-64f, -448f, -16f),
                AbsMax = new Vector3(64f, -352f, 96f),
            },
        };

        foreach ((bool useBih, bool dpArith) in new[] { (true, true), (true, false), (false, true), (false, false) })
        {
            CollisionWorld world = BuildMultiBrushWorld(useBih, dpArith);
            ulong hash = NavFieldIo.GeometryHash(world);

            NavField w1 = NavFieldBaker.Bake(world, "w18_synth", hash, entities, workers: 1);
            NavField w3 = NavFieldBaker.Bake(world, "w18_synth", hash, entities, workers: 3);
            NavField par3 = NavFieldBaker.BakeParallel(world, "w18_synth", hash, entities, threads: 3);
            NavField parDef = NavFieldBaker.BakeParallel(world, "w18_synth", hash, entities);

            AssertNavFieldsBitIdentical(w1, w3, $"synth(bih={useBih},dp={dpArith}) w1 vs w3");
            AssertNavFieldsBitIdentical(w1, par3, $"synth(bih={useBih},dp={dpArith}) w1 vs par3");
            AssertNavFieldsBitIdentical(w1, parDef, $"synth(bih={useBih},dp={dpArith}) w1 vs parDef");

            // Verify Wave 15 F2 / Wave 17 G1 collision-world & LethalHurtBoxes bindings preserved!
            Assert.True(MatchesCollisionWorld(w1, world));
            Assert.True(MatchesCollisionWorld(w3, world));
            Assert.True(IsAuthoritativeCollisionWorld(w1, world));
            Assert.True(IsAuthoritativeCollisionWorld(w3, world));
            Assert.Equal(1, GetLethalHurtBoxesCount(w1));
            Assert.Equal(GetLethalHurtBoxesHash(w1), GetLethalHurtBoxesHash(w3));
        }

        // 2. Real training-pool map geometry (stormkeep — strictly training pool, ZERO held-out maps!).
        string? dataRoot = ResolveTrainingMapDataRoot();
        if (dataRoot is not null)
        {
            var source = new MapCourseSource(dataRoot, "stormkeep", allowHeldOutForEvalOnly: false, maxResidentMaps: 2);
            MapCourseSource.PreparedMap? map = source.Prepare("stormkeep");
            Assert.NotNull(map);

            CollisionWorld realWorld = map!.World;
            ulong realHash = NavFieldIo.GeometryHash(realWorld);

            NavField serial = NavFieldBaker.Bake(realWorld, "stormkeep", realHash, workers: 1);
            NavField parallel3 = NavFieldBaker.Bake(realWorld, "stormkeep", realHash, workers: 3);
            NavField parallelDefault = NavFieldBaker.BakeParallel(realWorld, "stormkeep", realHash);

            AssertNavFieldsBitIdentical(serial, parallel3, "stormkeep w1 vs w3");
            AssertNavFieldsBitIdentical(serial, parallelDefault, "stormkeep w1 vs default");
            Assert.True(MatchesCollisionWorld(serial, realWorld));
            Assert.True(MatchesCollisionWorld(parallel3, realWorld));
            _out.WriteLine($"W18-A1 stormkeep: 0 differing columns across {serial.OccupiedColumns} occupied columns / {serial.SpanCount} spans (workers 1 vs 3 vs default)");
        }
    }

    // =============================================================================================
    // Track 2 (W18-B): 608-float 3-way contracts, exact fingerprint 0xc3e0b62f77802cc3,
    //                  mismatch rejection, 0..575 bit-parity, 576->608 zero-column parity & SIMD perf
    // =============================================================================================

    [Fact]
    public void W18_B_ThreeWayContracts_ExactFingerprints_MismatchRejection_AndCliValidation()
    {
        Assert.Equal(322, NeuralObservation.LegacySize);
        Assert.Equal(576, NeuralObservation.V2Size);
        Assert.Equal(608, NeuralObservation.V3Size);
        Assert.Equal(608, NeuralObservation.Size);
        Assert.Equal(576, NeuralObservation.OffLanding);
        Assert.Equal(576, NeuralObservation.OFF_LANDING);
        Assert.Equal(32, NeuralObservation.LandingFloats);
        Assert.Equal(32, NeuralObservation.LANDING_SIZE);
        Assert.Equal(23, ActionSpace.Size);
        Assert.Equal(8, ActionEncoding.Size);

        string desc322 = NeuralLayoutDescriptor.BuildLegacy();
        string desc576 = NeuralLayoutDescriptor.BuildV2();
        string desc608 = NeuralLayoutDescriptor.Build();

        Assert.Equal(0x0a87e28dc85c9e5eUL, NeuralLayoutDescriptor.Fingerprint(desc322));
        Assert.Equal(0xc3ef4af651a12912UL, NeuralLayoutDescriptor.Fingerprint(desc576));
        Assert.Equal(0xc3e0b62f77802cc3UL, NeuralLayoutDescriptor.Fingerprint(desc608));
        Assert.Equal(0xc3e0b62f77802cc3UL, NeuralLayoutDescriptor.CurrentFingerprint);
        Assert.Equal("c3e0b62f77802cc3", NeuralLayoutDescriptor.ShortForm);
        Assert.Contains(",landing=32|act:", desc608);
        Assert.DoesNotContain("landing=", desc576);
        Assert.DoesNotContain("landing=", desc322);

        // Validate all 3 contracts round-trip cleanly.
        PolicyNetwork net322 = PolicyNetwork.CreateUntrainedRecurrent(322, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 1801);
        PolicyNetwork net576 = PolicyNetwork.CreateUntrainedRecurrent(576, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 1802);
        PolicyNetwork net608 = PolicyNetwork.CreateUntrainedRecurrent(608, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 1803);

        Assert.Equal(0x0a87e28dc85c9e5eUL, net322.LayoutFingerprint);
        Assert.Equal(0xc3ef4af651a12912UL, net576.LayoutFingerprint);
        Assert.Equal(0xc3e0b62f77802cc3UL, net608.LayoutFingerprint);

        static byte[] SerializeV2(PolicyNetwork n)
        {
            using var ms = new MemoryStream();
            n.SaveV2(ms);
            return ms.ToArray();
        }

        byte[] bytes322 = SerializeV2(net322);
        byte[] bytes576 = SerializeV2(net576);
        byte[] bytes608 = SerializeV2(net608);

        foreach ((byte[] raw, int expectedIn, ulong expectedFp) in new[]
        {
            (bytes322, 322, 0x0a87e28dc85c9e5eUL),
            (bytes576, 576, 0xc3ef4af651a12912UL),
            (bytes608, 608, 0xc3e0b62f77802cc3UL),
        })
        {
            using var ms = new MemoryStream(raw);
            PolicyNetwork? loaded = PolicyNetwork.Read(ms, out string? err);
            Assert.Null(err);
            Assert.NotNull(loaded);
            Assert.Equal(expectedIn, loaded!.InputSize);
            Assert.Equal(expectedFp, loaded.LayoutFingerprint);
            Assert.True(NeuralLayoutDescriptor.IsSupportedPolicyShape(loaded));
        }

        // Reject unsupported widths & mismatched (width, fingerprint) pairs BEFORE allocation.
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PolicyNetwork.CreateUntrainedRecurrent(609, ActionSpace.Size, trunkWidth: 16, trunkLayers: 1, gruHidden: 8, seed: 1804));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PolicyNetwork.CreateUntrainedRecurrent(607, ActionSpace.Size, trunkWidth: 16, trunkLayers: 1, gruHidden: 8, seed: 1805));

        using (var ms = new MemoryStream())
            Assert.Throws<InvalidOperationException>(() =>
                net576.SaveV2(ms, layoutFingerprintOverride: NeuralLayoutDescriptor.CurrentFingerprint));
        using (var ms = new MemoryStream())
            Assert.Throws<InvalidOperationException>(() =>
                net608.SaveV2(ms, layoutFingerprintOverride: NeuralLayoutDescriptor.V2Fingerprint));

        static byte[] PatchV2Header(byte[] src, ulong newFingerprint, int? newInputSize = null)
        {
            byte[] copy = (byte[])src.Clone();
            int pos = 8;
            int labelLen = 0, shift = 0;
            while (true)
            {
                byte b = copy[pos++];
                labelLen |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            pos += labelLen;
            BinaryPrimitives.WriteUInt64LittleEndian(copy.AsSpan(pos, 8), newFingerprint);
            if (newInputSize.HasValue)
                BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(pos + 8, 4), newInputSize.Value);
            return copy;
        }

        // 576 actor with 608 fingerprint -> REJECT
        using (var ms = new MemoryStream(PatchV2Header(bytes576, NeuralLayoutDescriptor.CurrentFingerprint)))
            Assert.Null(PolicyNetwork.Read(ms, out _));
        // 608 actor with 576 fingerprint -> REJECT
        using (var ms = new MemoryStream(PatchV2Header(bytes608, NeuralLayoutDescriptor.V2Fingerprint)))
            Assert.Null(PolicyNetwork.Read(ms, out _));
        // 609-wide actor with 608 fingerprint -> REJECT
        using (var ms = new MemoryStream(PatchV2Header(bytes608, NeuralLayoutDescriptor.CurrentFingerprint, newInputSize: 609)))
            Assert.Null(PolicyNetwork.Read(ms, out _));
        // 322 actor with 608 fingerprint -> REJECT
        using (var ms = new MemoryStream(PatchV2Header(bytes322, NeuralLayoutDescriptor.CurrentFingerprint)))
            Assert.Null(PolicyNetwork.Read(ms, out _));

        // NeuralHost CLI --obs-size validation
        Assert.True(Program.ValidateCliArgs(new[] { "--obs-size", "322" }, out _));
        Assert.True(Program.ValidateCliArgs(new[] { "--obs-size", "576" }, out _));
        Assert.True(Program.ValidateCliArgs(new[] { "--obs-size", "608" }, out _));
        Assert.False(Program.ValidateCliArgs(new[] { "--obs-size", "609" }, out _));
        Assert.False(Program.ValidateCliArgs(new[] { "--obs-size", "575" }, out _));
    }

    [Fact]
    public void W18_B_BitParity_ZeroTo575_ZeroColumn576To608Expansion_SimdLatencyAndZeroAllocs()
    {
        // 1. Verify NeuralObservation.Build writes bit-identical 0..575 in 608 mode vs 576 mode (and 0..321 vs 322 mode)
        //    with 0 B heap allocations and <= 3 us for the 576..607 landing/clearance/recovery channels!
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -64f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid));
        col.BuildGrid();
        var gw = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch") { Origin = new Vector3(0f, 0f, 24f) },
        });
        gw.Boot("dm");

        try
        {
            NavField field = NavFieldBaker.Bake(col, "w18_parity", NavFieldIo.GeometryHash(col));
            NavDistanceField route = NavDistanceField.Build(field, new Vector3(768f, 0f, 24f));

            var bot = new Player
            {
                Origin = new Vector3(0f, 0f, 24f),
                Velocity = new Vector3(420f, 35f, 0f),
                ViewAngles = new Vector3(0f, 5f, 0f),
                Health = 100f,
                Mins = SpawnSystem.PlayerMins,
                Maxs = SpawnSystem.PlayerMaxs,
                Flags = EntFlags.OnGround,
            };
            MoveIntent intent = MoveIntent.Idle(new Vector3(768f, 0f, 24f));
            intent.Route = route;
            intent.CorridorA = new Vector3(256f, 0f, 24f);
            intent.CorridorB = new Vector3(512f, 0f, 24f);
            intent.Urgency = 0.9f;

            var ob322 = new NeuralObservation();
            var ob576 = new NeuralObservation();
            var ob608 = new NeuralObservation();
            ob322.Reset(bot.Velocity, bot.OnGround, 1f);
            ob576.Reset(bot.Velocity, bot.OnGround, 1f);
            ob608.Reset(bot.Velocity, bot.OnGround, 1f);

            var buf322 = new float[322];
            var buf576 = new float[576];
            var buf608 = new float[608];

            ob322.Build(bot, in intent, field, null, bot.ViewAngles, 1.0625f, traceFan: false, buf322);
            ob576.Build(bot, in intent, field, null, bot.ViewAngles, 1.0625f, traceFan: false, buf576);
            ob608.Build(bot, in intent, field, null, bot.ViewAngles, 1.0625f, traceFan: false, buf608);

            for (int i = 0; i < 322; i++)
                Assert.Equal(BitConverter.SingleToInt32Bits(buf322[i]), BitConverter.SingleToInt32Bits(buf608[i]));
            for (int i = 0; i < 576; i++)
                Assert.Equal(BitConverter.SingleToInt32Bits(buf576[i]), BitConverter.SingleToInt32Bits(buf608[i]));

            // Measure landing/clearance/recovery build latency (<= 3 us) & 0 B allocations.
            // Allow .NET Tiered Compilation (>100 ms background timer) to promote hot loops to Tier 1 before timing,
            // and measure allocations strictly outside Stopwatch creation.
            var landingBuf = new float[NeuralObservation.LandingFloats];
            var patchBuf = new float[NavField.PatchFloats];
            for (int i = 0; i < 5_000; i++)
            {
                field.SampleLocalPatch(bot.Origin, Vector3.UnitX, patchBuf);
                field.SampleLandingAndClearance(bot.Origin, bot.Velocity, bot.OnGround, bot.IsDucked, 800f, 260f, 360f, Vector3.UnitX, landingBuf);
            }
            System.Threading.Thread.Sleep(150);
            for (int i = 0; i < 5_000; i++)
            {
                field.SampleLocalPatch(bot.Origin, Vector3.UnitX, patchBuf);
                field.SampleLandingAndClearance(bot.Origin, bot.Velocity, bot.OnGround, bot.IsDucked, 800f, 260f, 360f, Vector3.UnitX, landingBuf);
            }

            long landingAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5_000; i++)
                field.SampleLandingAndClearance(bot.Origin, bot.Velocity, bot.OnGround, bot.IsDucked, 800f, 260f, 360f, Vector3.UnitX, landingBuf);
            long landingAlloc = GC.GetAllocatedBytesForCurrentThread() - landingAllocBefore;

            var swPatch = Stopwatch.StartNew();
            for (int i = 0; i < 20_000; i++)
                field.SampleLocalPatch(bot.Origin, Vector3.UnitX, patchBuf);
            swPatch.Stop();
            double patchUs = swPatch.Elapsed.TotalMilliseconds * 1000.0 / 20_000;

            var swLanding = Stopwatch.StartNew();
            const int landingIters = 20_000;
            for (int i = 0; i < landingIters; i++)
                field.SampleLandingAndClearance(bot.Origin, bot.Velocity, bot.OnGround, bot.IsDucked, 800f, 260f, 360f, Vector3.UnitX, landingBuf);
            swLanding.Stop();
            double landingUs = swLanding.Elapsed.TotalMilliseconds * 1000.0 / landingIters;
            _out.WriteLine($"W18-B patch={patchUs:F3} us, landing/clearance/recovery (32 floats)={landingUs:F3} us/call, {landingAlloc} B allocs over 5000 calls");
            Assert.Equal(0, landingAlloc);
#if !DEBUG
            Assert.True(landingUs <= 3.0, $"expected landing build <= 3.0 us, got {landingUs:F3} us");
#endif

            // Full 608-float NeuralObservation.Build zero-allocation check (traceFan: false).
            for (int i = 0; i < 200; i++)
                ob608.Build(bot, in intent, field, null, bot.ViewAngles, 2f + i * 0.0625f, traceFan: false, buf608);
            long obsAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
                ob608.Build(bot, in intent, field, null, bot.ViewAngles, 20f + i * 0.0625f, traceFan: false, buf608);
            long obsAlloc = GC.GetAllocatedBytesForCurrentThread() - obsAllocBefore;
            Assert.Equal(0, obsAlloc);
        }
        finally
        {
            gw.Shutdown();
        }

        // 2. Zero-regression 576 -> 608 zero-column weight expansion parity across 64 recurrent steps!
        string? repoRoot = FindRepoRoot();
        PolicyNetwork base576;
        byte[] base576Bytes;
        string bundled576 = repoRoot is not null
            ? Path.Combine(repoRoot, "data", "neural", "wave15c-phaseb-u600.vxpw")
            : "";
        if (File.Exists(bundled576))
        {
            base576Bytes = File.ReadAllBytes(bundled576);
            base576 = PolicyNetwork.Load(bundled576, out string? err)!;
            Assert.Null(err);
        }
        else
        {
            base576 = PolicyNetwork.CreateUntrainedRecurrent(576, ActionSpace.Size, trunkWidth: 256, trunkLayers: 2, gruHidden: 128, seed: 1810);
            using var ms = new MemoryStream();
            base576.SaveV2(ms);
            base576Bytes = ms.ToArray();
        }
        Assert.Equal(576, base576.InputSize);
        Assert.Equal(NeuralLayoutDescriptor.V2Fingerprint, base576.LayoutFingerprint);

        byte[] expanded608Bytes = ExpandV2BinaryZeroPadded576To608(base576Bytes);
        PolicyNetwork? expanded608;
        using (var ms = new MemoryStream(expanded608Bytes))
            expanded608 = PolicyNetwork.Read(ms, out string? err608);
        Assert.NotNull(expanded608);
        Assert.Equal(608, expanded608!.InputSize);
        Assert.Equal(NeuralLayoutDescriptor.CurrentFingerprint, expanded608.LayoutFingerprint);

        var sc576 = new PolicyNetwork.Scratch(base576);
        var sc608 = new PolicyNetwork.Scratch(expanded608);
        var out576 = new float[ActionSpace.Size];
        var out608 = new float[ActionSpace.Size];
        var obs608 = new float[608];
        var rng = new Random(18002);

        for (int step = 0; step < 64; step++)
        {
            if (step is 0 or 21 or 45)
            {
                sc576.Reset();
                sc608.Reset();
            }
            for (int i = 0; i < obs608.Length; i++)
                obs608[i] = (float)(rng.NextDouble() * 4.0 - 2.0);

            base576.Evaluate(obs608.AsSpan(0, 576), sc576, out576);
            expanded608.Evaluate(obs608, sc608, out608);

            for (int k = 0; k < ActionSpace.Size; k++)
                Assert.Equal(BitConverter.SingleToInt32Bits(out576[k]), BitConverter.SingleToInt32Bits(out608[k]));
            ReadOnlySpan<float> h576 = sc576.HiddenState;
            ReadOnlySpan<float> h608 = sc608.HiddenState;
            for (int k = 0; k < h576.Length; k++)
                Assert.Equal(BitConverter.SingleToInt32Bits(h576[k]), BitConverter.SingleToInt32Bits(h608[k]));
        }

        // 3. SIMD latency & 0 B allocations for BOTH 512x2+GRU(128) (<= 45 us) AND 256x2+GRU(128) (<= 25 us) on 608 inputs!
        foreach ((int width, double maxUs) in new[] { (512, 45.0), (256, 25.0) })
        {
            PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
                608, ActionSpace.Size, trunkWidth: width, trunkLayers: 2, gruHidden: 128, skipConcat: true, seed: 1800 + width);
            var sc = new PolicyNetwork.Scratch(net);
            var refSc = new PolicyNetwork.Scratch(net);
            var logits = new float[ActionSpace.Size];
            var refLogits = new float[ActionSpace.Size];

            // SIMD vs scalar parity check across 8 steps.
            for (int s = 0; s < 8; s++)
            {
                for (int i = 0; i < 608; i++) obs608[i] = MathF.Sin(i * 0.23f + s * 0.41f);
                net.Evaluate(obs608, sc, logits);
                net.EvaluateScalarReference(obs608, refSc, refLogits);
                for (int k = 0; k < ActionSpace.Size; k++)
                    Assert.True(MathF.Abs(logits[k] - refLogits[k]) < 1e-5f + 2e-6f * MathF.Abs(refLogits[k]));
                for (int k = 0; k < 128; k++)
                    Assert.True(MathF.Abs(sc.HiddenState[k] - refSc.HiddenState[k]) < 1e-5f);
            }

            // Warmup (allow Tier-1 JIT promotion) + zero-allocation check + median-of-3 latency check.
            for (int i = 0; i < 1500; i++) net.Evaluate(obs608, sc, logits);
            System.Threading.Thread.Sleep(50);
            for (int i = 0; i < 1500; i++) net.Evaluate(obs608, sc, logits);

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) net.Evaluate(obs608, sc, logits);
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.Equal(0, allocBytes);

            double[] samplesUs = new double[3];
            const int iters = 5_000;
            for (int r = 0; r < samplesUs.Length; r++)
            {
                sc.Reset();
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < iters; i++) net.Evaluate(obs608, sc, logits);
                sw.Stop();
                samplesUs[r] = sw.Elapsed.TotalMilliseconds * 1000.0 / iters;
            }
            Array.Sort(samplesUs);
            double usPerEval = samplesUs[1]; // median of 3 rounds
            _out.WriteLine($"W18-B SIMD 608-input {width}x2+GRU(128): median={usPerEval:F2} us/eval (min={samplesUs[0]:F2}, max={samplesUs[2]:F2}), {allocBytes} B allocs (budget <= {maxUs:F0} us)");
#if !DEBUG
            Assert.True(usPerEval <= maxUs, $"608-input {width}x2+GRU(128) SIMD {usPerEval:F2} us exceeded {maxUs:F0} us budget");
#endif
        }
    }

    private static byte[] ExpandV2BinaryZeroPadded576To608(byte[] srcBytes)
    {
        using var inMs = new MemoryStream(srcBytes);
        using var r = new BinaryReader(inMs, Encoding.UTF8, leaveOpen: true);
        using var outMs = new MemoryStream(srcBytes.Length + 200_000);
        using var w = new BinaryWriter(outMs, Encoding.UTF8, leaveOpen: true);

        uint magic = r.ReadUInt32();
        int version = r.ReadInt32();
        Assert.Equal(0x57505856u, magic);
        Assert.Equal(PolicyNetwork.Version2, version);

        string label = r.ReadString();
        ulong oldFp = r.ReadUInt64();
        Assert.Equal(NeuralLayoutDescriptor.V2Fingerprint, oldFp);

        int oldIn = r.ReadInt32();
        int outSize = r.ReadInt32();
        int trunkLayers = r.ReadInt32();
        int gruHidden = r.ReadInt32();
        uint flags = r.ReadUInt32();
        Assert.Equal(576, oldIn);

        const int newIn = 608;
        w.Write(magic);
        w.Write(version);
        w.Write(label + "-pad608");
        w.Write(NeuralLayoutDescriptor.CurrentFingerprint);
        w.Write(newIn);
        w.Write(outSize);
        w.Write(trunkLayers);
        w.Write(gruHidden);
        w.Write(flags);

        // obs_mean [608]: copy 0..575, pad 576..607 with 0f.
        for (int i = 0; i < oldIn; i++) w.Write(r.ReadSingle());
        for (int i = oldIn; i < newIn; i++) w.Write(0f);

        // obs_std [608]: copy 0..575, pad 576..607 with 1f.
        for (int i = 0; i < oldIn; i++) w.Write(r.ReadSingle());
        for (int i = oldIn; i < newIn; i++) w.Write(1f);

        // Trunk layer 0: [l0Out, 576] -> [l0Out, 608] zero-padded.
        Assert.True(trunkLayers >= 1);
        int l0Out = r.ReadInt32();
        byte l0Act = r.ReadByte();
        w.Write(l0Out);
        w.Write(l0Act);
        for (int o = 0; o < l0Out; o++)
        {
            for (int i = 0; i < oldIn; i++) w.Write(r.ReadSingle());
            for (int i = oldIn; i < newIn; i++) w.Write(0f);
        }
        // Layer 0 biases + all remaining bytes verbatim.
        byte[] tail = r.ReadBytes((int)(inMs.Length - inMs.Position));
        w.Write(tail);
        return outMs.ToArray();
    }

    [Fact]
    public void W18_B_LandingArcs_Clearances_RecoveryVector_AndSafetyVerifierTrigger()
    {
        var landing = new float[32];

        // 1. Flat open floor: grounded continue & jump safe (+1.0), lateral support 1.0, clearances 1.0, recovery valid;
        //    when airborne, jump hypotheses 588..599 (indices 12..23) emit exact unavailable (0, 0, 0, 0).
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -64f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid));
            col.BuildGrid();
            NavField field = NavFieldBaker.Bake(col, "w18_flat", NavFieldIo.GeometryHash(col));

            field.SampleLandingAndClearance(
                new Vector3(0f, 0f, 24f), new Vector3(360f, 0f, 0f), onGround: true, isDucked: false,
                800f, 260f, 360f, Vector3.UnitX, landing);

            for (int a = 0; a < 6; a++)
            {
                Assert.Equal(1f, landing[a * 4 + 0]);
                Assert.InRange(landing[a * 4 + 1], 0.5f, 1.0f);
                Assert.InRange(landing[a * 4 + 2], -0.05f, 0.05f);
                Assert.Equal(1f, landing[a * 4 + 3]);
            }
            // Clearances (left, right, forward, rear) all 1.0
            Assert.Equal(1f, landing[24]);
            Assert.Equal(1f, landing[25]);
            Assert.Equal(1f, landing[26]);
            Assert.Equal(1f, landing[27]);
            // Recovery valid
            Assert.Equal(1f, landing[31]);

            // Airborne: jump hypotheses [12..23] must be strictly unavailable (0, 0, 0, 0).
            field.SampleLandingAndClearance(
                new Vector3(0f, 0f, 64f), new Vector3(360f, 0f, 120f), onGround: false, isDucked: false,
                800f, 260f, 360f, Vector3.UnitX, landing);
            Assert.Equal(1f, landing[0]); // airborne continuation lands safely
            for (int k = 12; k < 24; k++)
                Assert.Equal(0f, landing[k]);
        }

        // 2. Jumpable gap (144 qu chasm) vs unbridgeable void cliff + recovery vector pointing back to safe ground!
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(64f, 256f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(208f, -256f, -64f), new Vector3(640f, 256f, 0f), SuperContents.Solid));
            col.BuildGrid();
            NavField field = NavFieldBaker.Bake(col, "w18_gap", NavFieldIo.GeometryHash(col));

            // Near lip at X=32 moving +X at 400 qu/s:
            // Walking straight falls into chasm (-1.0f), jumping straight clears 144 qu gap and lands safely (+1.0f)!
            field.SampleLandingAndClearance(
                new Vector3(32f, 0f, 24f), new Vector3(400f, 0f, 0f), onGround: true, isDucked: false,
                800f, 260f, 360f, Vector3.UnitX, landing);
            Assert.Equal(-1f, landing[0]);  // continue falls into void gap
            Assert.Equal(1f, landing[12]);  // jump clears gap and lands safely on far ledge!
            Assert.True(landing[26] < 0.5f, $"forward clearance near gap lip should be low, got {landing[26]}");
            Assert.Equal(1f, landing[27]);  // rear clearance open
            Assert.Equal(1f, landing[31]);  // recovery valid
            Assert.True(landing[28] <= 0.1f, $"recovery fwd should point back onto safe platform, got {landing[28]}");
        }

        // 3. Lava pit ahead + LethalHurtBox suspended over solid floor + solid wall ahead!
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(128f, 256f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(128f, -256f, -64f), new Vector3(640f, 256f, -16f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(128f, -256f, -16f), new Vector3(640f, 256f, 16f), SuperContents.Lava));
            col.BuildGrid();
            NavField lavaField = NavFieldBaker.Bake(col, "w18_lava", NavFieldIo.GeometryHash(col));

            lavaField.SampleLandingAndClearance(
                new Vector3(64f, 0f, 24f), new Vector3(360f, 0f, 0f), onGround: true, isDucked: false,
                800f, 260f, 360f, Vector3.UnitX, landing);
            Assert.Equal(-1f, landing[0]);  // continue into lava -> hazardous
            Assert.Equal(-1f, landing[12]); // jump into lava -> hazardous

            // LethalHurtBox suspended over otherwise completely solid floor!
            var solidCol = new CollisionWorld();
            solidCol.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(640f, 256f, 0f), SuperContents.Solid));
            solidCol.BuildGrid();
            var hurtEnts = new List<Entity>
            {
                new()
                {
                    ClassName = "trigger_hurt",
                    Dmg = 1000f,
                    AbsMin = new Vector3(96f, -256f, 0f),
                    AbsMax = new Vector3(224f, 256f, 128f),
                },
            };
            NavField hurtField = NavFieldBaker.Bake(solidCol, "w18_hurt", NavFieldIo.GeometryHash(solidCol), hurtEnts);
            hurtField.SampleLandingAndClearance(
                new Vector3(32f, 0f, 24f), new Vector3(360f, 0f, 0f), onGround: true, isDucked: false,
                800f, 260f, 360f, Vector3.UnitX, landing);
            Assert.Equal(-1f, landing[0]);  // swept LethalHurtBox overlap -> hazardous
            Assert.Equal(-1f, landing[12]); // swept jump overlap -> hazardous
            Assert.True(landing[26] <= 0.5f, $"forward clearance must stop at LethalHurtBox, got {landing[26]}");

            // Solid wall ahead -> blocked (-0.5f) & low forward clearance!
            var wallCol = new CollisionWorld();
            wallCol.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
            wallCol.AddBrush(Brush.FromBox(new Vector3(96f, -256f, 0f), new Vector3(256f, 256f, 256f), SuperContents.Solid));
            wallCol.BuildGrid();
            NavField wallField = NavFieldBaker.Bake(wallCol, "w18_wall", NavFieldIo.GeometryHash(wallCol));
            wallField.SampleLandingAndClearance(
                new Vector3(32f, 0f, 24f), new Vector3(360f, 0f, 0f), onGround: true, isDucked: false,
                800f, 260f, 360f, Vector3.UnitX, landing);
            Assert.Equal(-0.5f, landing[0]);
            Assert.Equal(-0.5f, landing[12]);
            Assert.True(landing[26] <= 0.5f, $"forward clearance must stop at wall, got {landing[26]}");
        }

        // 4. NeuralSafetyVerifier triggers on 608-input landing hazard / low forward clearance while staying OFF in S12!
        {
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(128f, 512f, 0f), SuperContents.Solid));
            col.BuildGrid();
            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch") { Origin = new Vector3(0f, 0f, 24f) },
            });
            gw.Boot("dm");
            try
            {
                NavField field = NavFieldBaker.Bake(col, "w18_sv", NavFieldIo.GeometryHash(col));
                var bot = new Player
                {
                    Origin = new Vector3(64f, 0f, 24f),
                    Velocity = new Vector3(360f, 0f, 0f),
                    ViewAngles = Vector3.Zero,
                    Health = 100f,
                    Mins = SpawnSystem.PlayerMins,
                    Maxs = SpawnSystem.PlayerMaxs,
                    Flags = EntFlags.OnGround | EntFlags.JumpReleased,
                };
                var obs = new float[NeuralObservation.Size];
                // Clear patch & context warnings so ONLY the new 608-input straight-continue/jump/clearance channels trigger!
                obs[NeuralObservation.OffLanding + 0] = -1f; // straight-continue hazardous
                obs[NeuralObservation.OffLanding + 26] = 0.25f;

                var verifier = new NeuralSafetyVerifier();
                var jumpOffCliff = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
                SafetyVerificationResult res = verifier.Evaluate(
                    bot, in jumpOffCliff, Vector3.UnitX, obs, field, route: null, features: null,
                    now: 1f, maxSpeed: 360f, worldMinsZ: -64f, isStage12: false);
                Assert.True(res.Evaluated);
                Assert.True(res.ChosenUnsafe);
                Assert.True(res.SafeAlternativeFound);
                Assert.True(res.Penalty > 0f && res.Penalty <= NeuralSafetyVerifier.MaxHazardPenalty);

                // Strictly OFF in Stage 12!
                SafetyVerificationResult s12Res = verifier.Evaluate(
                    bot, in jumpOffCliff, Vector3.UnitX, obs, field, route: null, features: null,
                    now: 1f, maxSpeed: 360f, worldMinsZ: -64f, isStage12: true);
                Assert.False(s12Res.Evaluated);
                Assert.Equal(0f, s12Res.Penalty);
            }
            finally
            {
                gw.Shutdown();
            }
        }
    }

    // =============================================================================================
    // Track 3 (W18-C): Velocity-relative pro-strafe hitting >= 650 qu/s @ 3s & >= 800 qu/s p90
    //                  on straight and gentle-bend runways with 0.00% extreme pitch & 0.00 spins/min
    // =============================================================================================

    [Fact]
    public void W18_C_VelocityRelativeProStrafe_Hits800PlusP90_WithSmoothGaze_AndZeroAllocs()
    {
        ResetWave18Cvars();
        try
        {
            foreach ((string label, CourseGenerator.Course course) in new[]
            {
                ("straight-runway", CourseGenerator.GenerateSpeedDrill(CourseGenerator.Stage.Flat, seed: 1801)),
                ("corridor-runway", CourseGenerator.GenerateSpeedDrill(CourseGenerator.Stage.Corridor, seed: 1802)),
            })
            {
                var gw = new GameWorld(course.World, new List<EntityDict>
                {
                    new("worldspawn"),
                    new("info_player_deathmatch") { Origin = course.Spawn },
                });
                gw.Boot("dm");
                try
                {
                    Cvars.Set("bot_neural_traversal_gaze", "1");
                    Cvars.Set("bot_neural_pro_strafe", "1");

                    NavField field = NavFieldBaker.Bake(course.World, "w18_strafe", NavFieldIo.GeometryHash(course.World));
                    NavDistanceField route = NavDistanceField.Build(field, course.Target);

                    Vector3 initDir = course.Target - course.Spawn;
                    initDir.Z = 0f;
                    initDir = Vector3.Normalize(initDir);
                    float initYaw = TraversalController.WrapAngle360(MathF.Atan2(initDir.Y, initDir.X) * (180f / MathF.PI));

                    var bot = new Player
                    {
                        Origin = course.Spawn,
                        OldOrigin = course.Spawn,
                        Velocity = Vector3.Zero,
                        Angles = new Vector3(0f, initYaw, 0f),
                        ViewAngles = new Vector3(0f, initYaw, 0f),
                        Mins = SpawnSystem.PlayerMins,
                        Maxs = SpawnSystem.PlayerMaxs,
                        MoveType = MoveType.Walk,
                        Solid = Solid.SlideBox,
                        Health = 100f,
                        Flags = EntFlags.OnGround | EntFlags.JumpReleased,
                    };

                    var physics = new PlayerPhysics();
                    var state = default(TraversalState);
                    TraversalController.Reset(ref state, bot);

                    var ribPts = new Vector3[NeuralObservation.RouteSamples];
                    var ribHaz = new float[NeuralObservation.RouteSamples];
                    var ribExtra = new float[NeuralObservation.RibbonExtraFloats];

                    float dt = 1f / 64f;
                    const int totalTicks = 448; // 7.0 s
                    var speeds = new List<float>(totalTicks);
                    float speedAt3s = 0f;
                    int extremePitchTicks = 0;
                    double unwrappedYaw = 0.0;
                    float prevYaw = initYaw;
                    double maxYawDelta2s = 0.0;
                    var yawHistory = new Queue<(double T, double Yaw)>();

                    Vector3 view = bot.ViewAngles;
                    Vector3 move = new(360f, 0f, 0f);
                    var act = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };

                    for (int t = 0; t < totalTicks; t++)
                    {
                        float now = 1f + t * dt;
                        if ((bot.Origin - course.Target).LengthSquared() < 320f * 320f)
                            break;

                        if ((t & 3) == 0)
                        {
                            route.SampleCompositeCorridorAndRibbon(
                                bot.Origin, null, 320f, NeuralObservation.RouteSpacing,
                                ribPts, ribHaz, ribExtra, out Vector3 near, out Vector3 far, out float dHere,
                                isAirborne: !bot.OnGround);

                            Vector3 frame = near - bot.Origin;
                            frame.Z = 0f;
                            frame = frame.LengthSquared() > 1f ? Vector3.Normalize(frame) : initDir;

                            var intent = MoveIntent.Idle(course.Target);
                            intent.Route = route;
                            intent.CorridorA = near;
                            intent.CorridorB = far;
                            intent.Urgency = 1f;
                            intent = WithPrecomputedRibbon(intent, ribPts, ribHaz, ribExtra, dHere, hasDHere: true);

                            TraversalController.BeginDecision(
                                ref state, bot, in intent, in act, frame, view, field, now, 360f,
                                hasFinalViewOverride: false, isCombatTracking: false, isSettledHold: false,
                                earlyBrakeActive: false, recenterActive: false, excludeProStrafe: false);
                        }

                        bool jmp = true;
                        TraversalController.AdvanceTick(
                            ref state, bot, field, dt, now, 360f,
                            gazeEnabled: true, proStrafeEnabled: true, shadowEnabled: false, preserveMaskedMove: false,
                            ref view, ref move, ref jmp, features: null);

                        bot.ViewAngles = view;
                        bot.Angles = view;
                        physics.Move(bot, new MovementInput
                        {
                            ViewAngles = view,
                            MoveValues = move,
                            FrameTime = dt,
                            ButtonJump = jmp,
                        });

                        float xySpeed = MathF.Sqrt(bot.Velocity.X * bot.Velocity.X + bot.Velocity.Y * bot.Velocity.Y);
                        speeds.Add(xySpeed);
                        if (t == 191) speedAt3s = xySpeed;

                        if (MathF.Abs(QMath.NormalizeSignedAngle(view.X)) > 60f)
                            extremePitchTicks++;

                        float dy = TraversalController.WrapAngle180(view.Y - prevYaw);
                        prevYaw = view.Y;
                        unwrappedYaw += dy;
                        yawHistory.Enqueue((now, unwrappedYaw));
                        while (yawHistory.Count > 1 && now - yawHistory.Peek().T > 2.0)
                            yawHistory.Dequeue();
                        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
                        foreach ((_, double yv) in yawHistory)
                        {
                            if (yv < minY) minY = yv;
                            if (yv > maxY) maxY = yv;
                        }
                        if (maxY - minY > maxYawDelta2s) maxYawDelta2s = maxY - minY;
                    }

                    speeds.Sort();
                    float p90 = speeds[(int)(0.90 * (speeds.Count - 1))];
                    float peak = speeds[^1];
                    _out.WriteLine($"W18-C {label}: 3s={speedAt3s:F1} qu/s, p90={p90:F1} qu/s, peak={peak:F1} qu/s, extremePitchTicks={extremePitchTicks}, max2sYawSpan={maxYawDelta2s:F1} deg");

                    Assert.True(speedAt3s >= 650f, $"{label}: expected speed at 3s >= 650 qu/s, got {speedAt3s:F1}");
                    Assert.True(p90 >= 800f, $"{label}: expected p90 >= 800 qu/s, got {p90:F1}");
                    Assert.Equal(0, extremePitchTicks);
                    Assert.True(maxYawDelta2s < 360.0, $"{label}: detected 360-deg spin ({maxYawDelta2s:F1} deg in 2s)");

                    // Zero hot-path allocations across TraversalController.BeginDecision + AdvanceTick!
                    var allocIntent = MoveIntent.Idle(course.Target);
                    allocIntent.Route = route;
                    allocIntent.CorridorA = course.Spawn + initDir * 256f;
                    allocIntent.CorridorB = course.Spawn + initDir * 512f;
                    allocIntent.Urgency = 1f;
                    allocIntent = WithPrecomputedRibbon(allocIntent, ribPts, ribHaz, ribExtra, 1200f, hasDHere: true);
                    bot.Origin = course.Spawn + initDir * 256f;
                    bot.Velocity = initDir * 600f;
                    bot.Flags &= ~EntFlags.OnGround;
                    for (int w = 0; w < 200; w++)
                    {
                        bool jw = true;
                        TraversalController.BeginDecision(ref state, bot, in allocIntent, in act, initDir, view, field, 10f + w * dt, 360f, false, false, false, false, false, false);
                        TraversalController.AdvanceTick(ref state, bot, field, dt, 10f + w * dt, 360f, true, true, false, false, ref view, ref move, ref jw, features: null);
                    }
                    long tcAllocBefore = GC.GetAllocatedBytesForCurrentThread();
                    for (int k = 0; k < 2000; k++)
                    {
                        bool jk = true;
                        TraversalController.BeginDecision(ref state, bot, in allocIntent, in act, initDir, view, field, 20f + k * dt, 360f, false, false, false, false, false, false);
                        TraversalController.AdvanceTick(ref state, bot, field, dt, 20f + k * dt, 360f, true, true, false, false, ref view, ref move, ref jk, features: null);
                    }
                    long tcAlloc = GC.GetAllocatedBytesForCurrentThread() - tcAllocBefore;
                    Assert.Equal(0, tcAlloc);
                }
                finally
                {
                    gw.Shutdown();
                }
            }
        }
        finally
        {
            ResetWave18Cvars();
        }
    }

    // =============================================================================================
    // Track 3 (W18-C): Launch safety envelope formula, grounded ballistic airtime fix, cliff overshoot
    //                  prevention (100% survival), effective jump cancellation across all 4 input paths,
    //                  strict preservation of required gap jumps / jump pads / movement weapons,
    //                  and safe-runway-gated speed reward shaping
    // =============================================================================================

    [Fact]
    public void W18_C_LaunchSafetyEnvelope_CliffOvershootPrevention_AndEffectiveJumpCancellation()
    {
        var previousServices = Api.Services;
        ResetWave18Cvars();
        try
        {
            // 1. Physics-based required runway clearance formula & grounded ballistic airtime fix.
            //    Isolate ambient services so stock defaults (g=800, jv=260) are tested even if a prior test loaded vortex-physics.cfg (730/248).
            Api.Services = null!;
            var botRef = new Player
            {
                Origin = new Vector3(0f, 0f, 24f),
                Velocity = new Vector3(360f, 0f, 0f),
                Flags = EntFlags.OnGround,
                Mins = SpawnSystem.PlayerMins,
                Maxs = SpawnSystem.PlayerMaxs,
            };
            float c360 = TraversalController.ComputeRequiredRunwayClearance(botRef, field: null, 360f, assumeJumpIfGrounded: true);
            float c650 = TraversalController.ComputeRequiredRunwayClearance(botRef, field: null, 650f, assumeJumpIfGrounded: true);
            float c850 = TraversalController.ComputeRequiredRunwayClearance(botRef, field: null, 850f, assumeJumpIfGrounded: true);
            _out.WriteLine($"W18-C requiredClearance: 360->{c360:F1} qu, 650->{c650:F1} qu, 850->{c850:F1} qu");

            Assert.InRange(c360, 415f, 425f);   // ~420 qu
            Assert.InRange(c650, 847f, 857f);   // ~852 qu
            Assert.InRange(c850, 1220f, 1232f); // ~1,226 qu

            // Grounded ballistic airtime MUST be non-zero (0.65s at stock g=800, jv=260) when hop is imminent!
            float groundedAir = TraversalController.EstimateBallisticAirTime(botRef, null, assumeJumpIfGrounded: true, out float gStock, out float jvStock);
            Assert.Equal(800f, gStock);
            Assert.Equal(260f, jvStock);
            Assert.InRange(groundedAir, 0.64f, 0.66f);

            // 2. Corridor ending in a cliff/void turn (L-shaped cliff corridor):
            //    Bot sprints down +X toward a 90-degree left (+Y) turn right at a sheer void drop at X=1408!
            //    With gaze=1 + pro_strafe=1 and a policy continuously commanding forward + jump, the launch
            //    safety envelope disables pro-strafe AND effective jump cancellation clears held/repeated jump
            //    across tick 0 and repeat ticks 1..3 so the bot NEVER overshoots off the cliff!
            var cliffCol = new CollisionWorld();
            // Long approach runway X=[0..1408], Y=[-192..192]
            cliffCol.AddBrush(Brush.FromBox(new Vector3(0f, -192f, -64f), new Vector3(1408f, 192f, 0f), SuperContents.Solid));
            // Left turn exit runway X=[1024..1408], Y=[192..1280] (void past X > 1408!)
            cliffCol.AddBrush(Brush.FromBox(new Vector3(1024f, 192f, -64f), new Vector3(1408f, 1280f, 0f), SuperContents.Solid));
            cliffCol.BuildGrid();

            var gwCliff = new GameWorld(cliffCol, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch") { Origin = new Vector3(128f, 0f, 24f) },
            });
            gwCliff.Boot("dm");
            try
            {
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");

                NavField cliffField = NavFieldBaker.Bake(cliffCol, "w18_cliff_turn", NavFieldIo.GeometryHash(cliffCol));
                Vector3 goal = new(1216f, 1088f, 24f);
                NavDistanceField cliffRoute = NavDistanceField.Build(cliffField, goal);
                var cliffFeatures = new MapFeatures();
                cliffFeatures.Build(gwCliff.Services.EntityTable.All, gwCliff.Warpzones.Zones);

                PolicyNetwork dummyNet = PolicyNetwork.CreateUntrained(NeuralObservation.Size, ActionSpace.Size, hiddenWidth: 16, hiddenLayers: 1);
                var svc = NeuralBotService.ForPreparedMap(dummyNet, cliffField, cliffFeatures, "w18_cliff_turn");
                gwCliff.Bots.Neural = svc;
                Cvars.Set("bot_neural", "1");

                // Test across 3 approach speeds/starts via full BotBrain.ThinkProduce (exercising tick 0 AND repeat ticks 1..3!).
                int completions = 0;
                int cancelCount = 0;
                foreach (float startX in new[] { 128f, 384f, 640f })
                {
                    Player p = gwCliff.Clients.ClientConnect(isBot: true, netName: $"cliff_{startX}").Player;
                    BotBrain brain = gwCliff.Bots.BrainOf(p)!;
                    brain.Locomotor = new NeuralLocomotor(dummyNet)
                    {
                        UseExternalAction = true,
                        PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 },
                    };
                    brain.Neural = svc;

                    p.Origin = new Vector3(startX, 0f, 24f);
                    p.OldOrigin = p.Origin;
                    p.Velocity = new Vector3(450f, 0f, 0f);
                    p.ViewAngles = Vector3.Zero;
                    p.Angles = Vector3.Zero;
                    p.Flags = EntFlags.OnGround | EntFlags.JumpReleased;
                    brain.ResetForNewEpisode(gwCliff.Time);
                    brain.Locomotor.Reset(p, gwCliff.Time);

                    var ribPts = new Vector3[NeuralObservation.RouteSamples];
                    var ribHaz = new float[NeuralObservation.RouteSamples];
                    var ribExtra = new float[NeuralObservation.RibbonExtraFloats];

                    brain.IntentOverride = baseIntent =>
                    {
                        cliffRoute.SampleCompositeCorridorAndRibbon(
                            p.Origin, null, 320f, NeuralObservation.RouteSpacing,
                            ribPts, ribHaz, ribExtra, out Vector3 near, out Vector3 far, out float dHere,
                            isAirborne: !p.OnGround);
                        baseIntent.GoalPos = goal;
                        baseIntent.OriginalGoalPos = goal;
                        baseIntent.HasOriginalGoalPos = true;
                        baseIntent.Route = cliffRoute;
                        baseIntent.CorridorA = near;
                        baseIntent.CorridorB = far;
                        baseIntent.Urgency = 1f;
                        return WithPrecomputedRibbon(baseIntent, ribPts, ribHaz, ribExtra, dHere, hasDHere: true);
                    };

                    var physics = new PlayerPhysics();
                    bool fell = false;
                    bool reached = false;
                    float dt = 1f / 64f;

                    for (int tick = 0; tick < 512; tick++)
                    {
                        // Policy continuously holds forward along corridor + jump (worst-case optional speed hop!).
                        Vector3 nextDir = cliffRoute.PointAlongRoute(p.Origin, 192f) - p.Origin;
                        nextDir.Z = 0f;
                        Vector3 toGoalXY = goal - p.Origin;
                        toGoalXY.Z = 0f;
                        Vector3 frameDir = toGoalXY.LengthSquared() > 1f ? Vector3.Normalize(toGoalXY) : Vector3.UnitX;
                        Vector3 wishDir = nextDir.LengthSquared() > 1f ? Vector3.Normalize(nextDir) : frameDir;
                        // Express wishDir in goal frame (frameDir) for PendingExternalAction.
                        float mf = wishDir.X * frameDir.X + wishDir.Y * frameDir.Y;
                        float mr = wishDir.X * frameDir.Y - wishDir.Y * frameDir.X;
                        brain.Locomotor.PendingExternalAction = new NeuralAction
                        {
                            MoveForward = mf,
                            MoveRight = mr,
                            Jump = true,
                            WeaponSelect = -1,
                        };

                        MovementInput cmd = brain.ThinkProduce(p, dt);
                        if (brain.Locomotor.LastUnsafeHopCancelled)
                        {
                            cancelCount++;
                            Assert.False(cmd.ButtonJump, "cancelled unsafe hop MUST emit ButtonJump == false!");
                            Assert.False(brain.IsJumpHeld(gwCliff.Time), "cancelled unsafe hop MUST clear _jumpTime!");
                        }

                        physics.Move(p, cmd);
                        if (p.Origin.Z < -128f)
                        {
                            fell = true;
                            break;
                        }
                        if ((p.Origin - goal).LengthSquared() <= 128f * 128f)
                        {
                            reached = true;
                            break;
                        }
                    }

                    Assert.False(fell, $"startX={startX}: bot overshot cliff despite launch safety envelope & jump cancellation!");
                    Assert.True(reached, $"startX={startX}: bot did not complete L-turn cliff corridor (pos={p.Origin})");
                    completions++;
                }

                Assert.Equal(3, completions);
                Assert.True(cancelCount > 0, "expected effective jump cancellation to trigger when approaching the cliff");
                _out.WriteLine($"W18-C cliff corridor: {completions}/3 completed (100%), {cancelCount} unsafe optional hops cancelled cleanly");

                // 3. Verify jump cancellation NEVER suppresses:
                //    (a) required gap jumps (ribbon Transition == Jump),
                //    (b) jump pads / teleporters (ribbon Transition == JumpPad / TeleporterOrWarpzone),
                //    (c) movement weapons (OwnerMode == MovementWeapon)!
                var botSafe = new Player
                {
                    Origin = new Vector3(1344f, 0f, 24f), // 64 qu before cliff!
                    Velocity = new Vector3(450f, 0f, 0f),
                    ViewAngles = Vector3.Zero,
                    Health = 100f,
                    Mins = SpawnSystem.PlayerMins,
                    Maxs = SpawnSystem.PlayerMaxs,
                    Flags = EntFlags.OnGround | EntFlags.JumpReleased,
                };
                var ribPts2 = new Vector3[6];
                var ribHaz2 = new float[6];
                var ribExtra2 = new float[24];
                for (int i = 0; i < 6; i++)
                {
                    ribPts2[i] = botSafe.Origin + new Vector3((i + 1) * 200f, 0f, 0f);
                    ribExtra2[i * 4 + 0] = 1f;
                    ribExtra2[i * 4 + 3] = 1f;
                }

                // Baseline ordinary FlatWalk near cliff -> MUST cancel unsafe optional hop!
                {
                    var st = default(TraversalState);
                    TraversalController.Reset(ref st, botSafe);
                    var intent = MoveIntent.Idle(botSafe.Origin + new Vector3(800f, 0f, 0f));
                    intent.Route = cliffRoute;
                    intent.CorridorA = botSafe.Origin + new Vector3(200f, 0f, 0f);
                    intent.CorridorB = botSafe.Origin + new Vector3(400f, 0f, 0f);
                    intent.Urgency = 1f;
                    intent = WithPrecomputedRibbon(intent, ribPts2, ribHaz2, ribExtra2); // FlatWalk = 0.0
                    var actJump = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
                    TraversalController.BeginDecision(ref st, botSafe, in intent, in actJump, Vector3.UnitX, Vector3.Zero, cliffField,
                        1f, 360f, false, false, false, false, false, false);
                    Vector3 vw = Vector3.Zero, mv = new(360f, 0f, 0f);
                    bool jmp = true;
                    TraversalController.AdvanceTick(ref st, botSafe, cliffField, 1f / 64f, 1f, 360f,
                        true, true, false, false, ref vw, ref mv, ref jmp, cliffFeatures);
                    Assert.False(jmp);
                    Assert.True(st.UnsafeHopCancelled);
                }

                // (a) Required gap jump & (b) JumpPad & Teleporter -> MUST NOT cancel!
                foreach (float transCat in new[]
                {
                    NeuralObservation.RibbonTransition.Jump,
                    NeuralObservation.RibbonTransition.JumpPad,
                    NeuralObservation.RibbonTransition.TeleporterOrWarpzone,
                })
                {
                    ribExtra2[2] = transCat;
                    var st = default(TraversalState);
                    TraversalController.Reset(ref st, botSafe);
                    var intent = MoveIntent.Idle(botSafe.Origin + new Vector3(800f, 0f, 0f));
                    intent.Route = cliffRoute;
                    intent.CorridorA = botSafe.Origin + new Vector3(200f, 0f, 0f);
                    intent.CorridorB = botSafe.Origin + new Vector3(400f, 0f, 0f);
                    intent.Urgency = 1f;
                    intent = WithPrecomputedRibbon(intent, ribPts2, ribHaz2, ribExtra2);
                    var actJump = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
                    TraversalController.BeginDecision(ref st, botSafe, in intent, in actJump, Vector3.UnitX, Vector3.Zero, cliffField,
                        1f, 360f, false, false, false, false, false, false);
                    Vector3 vw = Vector3.Zero, mv = new(360f, 0f, 0f);
                    bool jmp = true;
                    TraversalController.AdvanceTick(ref st, botSafe, cliffField, 1f / 64f, 1f, 360f,
                        true, true, false, false, ref vw, ref mv, ref jmp, cliffFeatures);
                    Assert.True(jmp, $"transition category {transCat} MUST NOT be cancelled!");
                    Assert.False(st.UnsafeHopCancelled);
                }

                // (c) Movement weapon ownership -> MUST NOT cancel!
                {
                    ribExtra2[2] = NeuralObservation.RibbonTransition.FlatWalk;
                    var st = default(TraversalState);
                    TraversalController.Reset(ref st, botSafe);
                    var intent = MoveIntent.Idle(botSafe.Origin + new Vector3(800f, 0f, 0f));
                    intent.Route = cliffRoute;
                    intent.WeaponMovementAllowed = true;
                    intent.WeaponCommitActive = true;
                    intent.Urgency = 1f;
                    intent = WithPrecomputedRibbon(intent, ribPts2, ribHaz2, ribExtra2);
                    var actJump = new NeuralAction { MoveForward = 1f, Jump = true, Attack1 = true, WeaponSelect = -1 };
                    TraversalController.BeginDecision(ref st, botSafe, in intent, in actJump, Vector3.UnitX, Vector3.Zero, cliffField,
                        1f, 360f, false, false, false, false, false, false);
                    Assert.Equal(TraversalOwnerMode.MovementWeapon, st.OwnerMode);
                    Vector3 vw = Vector3.Zero, mv = new(360f, 0f, 0f);
                    bool jmp = true;
                    TraversalController.AdvanceTick(ref st, botSafe, cliffField, 1f / 64f, 1f, 360f,
                        true, true, false, false, ref vw, ref mv, ref jmp, cliffFeatures);
                    Assert.True(jmp, "movement-weapon jump MUST NOT be cancelled!");
                    Assert.False(st.UnsafeHopCancelled);
                }

                // (d) Held-jump (_jumpTime) cancellation when policy stops pressing Jump right near the cliff!
                {
                    Player pHeld = gwCliff.Clients.ClientConnect(isBot: true, netName: "cliff_held").Player;
                    BotBrain bHeld = gwCliff.Bots.BrainOf(pHeld)!;
                    bHeld.Locomotor = new NeuralLocomotor(dummyNet)
                    {
                        UseExternalAction = true,
                        PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 },
                    };
                    bHeld.Neural = svc;
                    pHeld.Origin = new Vector3(128f, 0f, 24f);
                    pHeld.Velocity = new Vector3(360f, 0f, 0f);
                    pHeld.ViewAngles = Vector3.Zero;
                    pHeld.Flags = EntFlags.OnGround | EntFlags.JumpReleased;
                    bHeld.ResetForNewEpisode(gwCliff.Time);
                    bHeld.Locomotor.Reset(pHeld, gwCliff.Time);

                    var ribPtsH = new Vector3[NeuralObservation.RouteSamples];
                    var ribHazH = new float[NeuralObservation.RouteSamples];
                    var ribExtraH = new float[NeuralObservation.RibbonExtraFloats];
                    bHeld.IntentOverride = baseIntent =>
                    {
                        cliffRoute.SampleCompositeCorridorAndRibbon(
                            pHeld.Origin, null, 320f, NeuralObservation.RouteSpacing,
                            ribPtsH, ribHazH, ribExtraH, out Vector3 near, out Vector3 far, out float dHere,
                            isAirborne: !pHeld.OnGround);
                        baseIntent.GoalPos = goal;
                        baseIntent.Route = cliffRoute;
                        baseIntent.CorridorA = near;
                        baseIntent.CorridorB = far;
                        baseIntent.Urgency = 1f;
                        return WithPrecomputedRibbon(baseIntent, ribPtsH, ribHazH, ribExtraH, dHere, hasDHere: true);
                    };

                    // First think far from cliff sets _jumpTime = now (JumpHeld becomes true).
                    MovementInput firstCmd = bHeld.ThinkProduce(pHeld, 1f / 64f);
                    Assert.True(firstCmd.ButtonJump);
                    Assert.True(bHeld.IsJumpHeld(gwCliff.Time));

                    // Now teleport right to the cliff lip and set policy Jump=false: ONLY _jumpTime (jumpHeld) wants jump!
                    pHeld.Origin = new Vector3(1344f, 0f, 24f);
                    pHeld.Velocity = new Vector3(450f, 0f, 0f);
                    pHeld.Flags = EntFlags.OnGround | EntFlags.JumpReleased;
                    bHeld.Locomotor.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = false, WeaponSelect = -1 };
                    // Drain repeat ticks and verify cancellation clears _jumpTime even when policy Jump==false!
                    bool sawCancel = false;
                    for (int k = 0; k < 5; k++)
                    {
                        MovementInput c = bHeld.ThinkProduce(pHeld, 1f / 64f);
                        if (bHeld.Locomotor.LastUnsafeHopCancelled)
                        {
                            sawCancel = true;
                            Assert.False(c.ButtonJump);
                            Assert.False(bHeld.IsJumpHeld(gwCliff.Time));
                            break;
                        }
                    }
                    Assert.True(sawCancel, "expected effective jump cancellation to cancel held _jumpTime jump too!");
                }

                // (e) Disconnected trick-jump / long-gap platforms (e.g. S8 TrickJumps where start island has
                //     no walkable route to far platform): MUST NOT cancel approach or takeoff jumps!
                {
                    CourseGenerator.Course trick = CourseGenerator.Generate(CourseGenerator.Stage.TrickJumps, seed: 1808);
                    NavField trickField = NavFieldBaker.Bake(trick.World, "w18_trick", NavFieldIo.GeometryHash(trick.World));
                    NavDistanceField trickRoute = NavDistanceField.Build(trickField, trick.Target);
                    Vector3 toTgt = trick.Target - trick.Spawn;
                    toTgt.Z = 0f;
                    Vector3 fwd = Vector3.Normalize(toTgt);
                    var trickBot = new Player
                    {
                        Origin = trick.Spawn + fwd * 760f, // near takeoff lip
                        Velocity = fwd * 520f,
                        ViewAngles = Vector3.Zero,
                        Health = 100f,
                        Mins = SpawnSystem.PlayerMins,
                        Maxs = SpawnSystem.PlayerMaxs,
                        Flags = EntFlags.OnGround | EntFlags.JumpReleased,
                    };
                    var st = default(TraversalState);
                    TraversalController.Reset(ref st, trickBot);
                    var intent = MoveIntent.Idle(trick.Target);
                    intent.Route = trickRoute;
                    intent.CorridorA = trick.Target;
                    intent.CorridorB = trick.Target;
                    intent.Urgency = 1f;
                    var ribP = new Vector3[6];
                    var ribH = new float[6];
                    var ribE = new float[24];
                    for (int i = 0; i < 6; i++) { ribP[i] = trick.Target; ribE[i * 4 + 2] = NeuralObservation.RibbonTransition.Blocked; }
                    intent = WithPrecomputedRibbon(intent, ribP, ribH, ribE, NavDistanceField.Unreachable, hasDHere: true);
                    var actJ = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
                    TraversalController.BeginDecision(ref st, trickBot, in intent, in actJ, fwd, Vector3.Zero, trickField,
                        1f, 360f, false, false, false, false, false, false);
                    Assert.True(st.RouteRequiresJumpOrTransit, "disconnected trick-jump island must preserve required jumps");
                    Vector3 vw = Vector3.Zero, mv = new(360f, 0f, 0f);
                    bool jmp = true;
                    TraversalController.AdvanceTick(ref st, trickBot, trickField, 1f / 64f, 1f, 360f,
                        true, true, false, false, ref vw, ref mv, ref jmp, features: null);
                    Assert.True(jmp, "trick-jump takeoff jump MUST NOT be cancelled!");
                    Assert.False(st.UnsafeHopCancelled);

                    // Also verify segment-1 (200..400 qu) aligned approach run-up into a required gap jump is preserved!
                    var stRunup = default(TraversalState);
                    TraversalController.Reset(ref stRunup, botSafe);
                    var runupExtra = new float[24];
                    for (int i = 0; i < 6; i++) { runupExtra[i * 4 + 0] = 1f; runupExtra[i * 4 + 3] = 1f; }
                    runupExtra[2] = NeuralObservation.RibbonTransition.FlatWalk;
                    runupExtra[NeuralObservation.RibbonExtraChannels + 2] = NeuralObservation.RibbonTransition.Jump;
                    var runupIntent = MoveIntent.Idle(botSafe.Origin + new Vector3(800f, 0f, 0f));
                    runupIntent.Route = cliffRoute;
                    runupIntent.CorridorA = botSafe.Origin + new Vector3(200f, 0f, 0f);
                    runupIntent.CorridorB = botSafe.Origin + new Vector3(400f, 0f, 0f);
                    runupIntent.Urgency = 1f;
                    runupIntent = WithPrecomputedRibbon(runupIntent, ribPts2, ribHaz2, runupExtra, 600f, hasDHere: true);
                    TraversalController.BeginDecision(ref stRunup, botSafe, in runupIntent, in actJ, Vector3.UnitX, Vector3.Zero, cliffField,
                        1f, 360f, false, false, false, false, false, false);
                    Assert.True(stRunup.RouteRequiresGapJump);
                    Vector3 vwR = Vector3.Zero, mvR = new(360f, 0f, 0f);
                    bool jmpR = true;
                    TraversalController.AdvanceTick(ref stRunup, botSafe, cliffField, 1f / 64f, 1f, 360f,
                        true, true, false, false, ref vwR, ref mvR, ref jmpR, cliffFeatures);
                    Assert.True(jmpR, "aligned approach run-up hop into a required gap jump MUST NOT be cancelled!");
                    Assert.False(stRunup.UnsafeHopCancelled);
                }
            }
            finally
            {
                gwCliff.Shutdown();
            }
        }
        finally
        {
            ResetWave18Cvars();
            Api.Services = previousServices;
        }
    }

    [Fact]
    public void W18_C_TrainingEnv_608Obs_AndSafeRunwayGatedSpeedShaping()
    {
        ResetWave18Cvars();
        try
        {
            // Run identical S1 speed-drill episodes in 608-float mode with pro_strafe=1 vs pro_strafe=0:
            // verify 608-float observation negotiation, populated safe landing channels [576..607],
            // higher achieved speed and strictly positive safe-runway speed shaping under pro_strafe=1.
            float RunSpeedDrillReturn(bool proStrafe, out float maxSpeedObserved, out float straightContinueFeas)
            {
                TrainingEnv.ExtraCvars["bot_neural_speed_drills"] = "1";
                TrainingEnv.ExtraCvars["bot_neural_traversal_gaze"] = proStrafe ? "1" : "0";
                TrainingEnv.ExtraCvars["bot_neural_pro_strafe"] = proStrafe ? "1" : "0";
                TrainingEnv.ExtraCvars["bot_neural_auto_reset"] = "0";
                var cfg = new TrainingEnv.Config
                {
                    Stage = CourseGenerator.Stage.Flat,
                    Agents = 1,
                    Seed = 1807,
                    MaxSteps = 120,
                    ObsSize = NeuralObservation.Size,
                    TraceFan = false,
                };
                var env = new TrainingEnv(cfg);
                try
                {
                    Assert.Equal(608, env.ActiveObservationSize);
                    Assert.Equal(NeuralLayoutDescriptor.CurrentFingerprint, NeuralLayoutDescriptor.FingerprintForSize(env.ActiveObservationSize));

                    var obs = new float[env.ActiveObservationSize];
                    var rewards = new float[1];
                    var dones = new byte[1];
                    var truncs = new byte[1];
                    var act = new float[ActionEncoding.Size];
                    act[0] = 1f; // MoveTable[1] = forward
                    act[1] = 1f; // Jump = true

                    env.Reset(obs);
                    straightContinueFeas = obs[NeuralObservation.OffLanding + 0];
                    maxSpeedObserved = 0f;
                    float totalReward = 0f;
                    for (int step = 0; step < 64; step++)
                    {
                        env.Step(act, obs, rewards, dones, truncs);
                        totalReward += rewards[0];
                        // obs[0], obs[1] = horizontal velocity components / 400f
                        float sp = MathF.Sqrt(obs[0] * obs[0] + obs[1] * obs[1]) * 400f;
                        if (sp > maxSpeedObserved) maxSpeedObserved = sp;
                        if (dones[0] != 0 || truncs[0] != 0) break;
                    }
                    return totalReward;
                }
                finally
                {
                    env.Shutdown();
                    TrainingEnv.ExtraCvars.Remove("bot_neural_speed_drills");
                    TrainingEnv.ExtraCvars.Remove("bot_neural_traversal_gaze");
                    TrainingEnv.ExtraCvars.Remove("bot_neural_pro_strafe");
                    TrainingEnv.ExtraCvars.Remove("bot_neural_auto_reset");
                }
            }

            float retOff = RunSpeedDrillReturn(proStrafe: false, out float maxSpOff, out float feasOff);
            float retOn = RunSpeedDrillReturn(proStrafe: true, out float maxSpOn, out float feasOn);
            _out.WriteLine($"W18-C TrainingEnv S1 speed-drill (608-obs): off=(maxSp={maxSpOff:F1} qu/s, ret={retOff:F2}, feas={feasOff:F1}), on=(maxSp={maxSpOn:F1} qu/s, ret={retOn:F2}, feas={feasOn:F1})");

            Assert.Equal(1f, feasOff);
            Assert.Equal(1f, feasOn);
            Assert.True(maxSpOn >= 700f, $"expected S1 speed-drill pro_strafe=1 max speed >= 700 qu/s, got {maxSpOn:F1}");
            Assert.True(maxSpOn > maxSpOff + 80f, $"expected pro_strafe=1 ({maxSpOn:F1}) >> pro_strafe=0 ({maxSpOff:F1})");
            Assert.True(retOn > retOff, $"expected safe-runway speed shaping to yield higher return under pro_strafe=1 ({retOn:F2} vs {retOff:F2})");
        }
        finally
        {
            ResetWave18Cvars();
        }
    }

    // =============================================================================================
    // Astra Audit Finding #5: Required-jump takeoff preservation across overhanging precision-gap rim
    // =============================================================================================

    [Fact]
    public void W18_C_PrecisionGapRimTakeoff_PreservesRequiredJump_WithoutWeakeningCliffSafety()
    {
        ResetWave18Cvars();
        try
        {
            // Precision-landing gap geometry matching CourseGenerator TrickJumps variant 2:
            // launch slab X=[-1100..0], Y=[-176..176], top=0; 256-qu gap; narrow far pad X=[256..900], Y=[-76..76], top=16;
            // lethal trigger_hurt pit at Z=-320.
            var col = new CollisionWorld();
            col.AddBrush(Brush.FromBox(new Vector3(-1100f, -176f, -64f), new Vector3(0f, 176f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(256f, -76f, -48f), new Vector3(900f, 76f, 16f), SuperContents.Solid));
            col.BuildGrid();

            var hurtEnts = new List<Entity>
            {
                new()
                {
                    ClassName = "trigger_hurt",
                    Dmg = 1000f,
                    AbsMin = new Vector3(-1300f, -1500f, -448f),
                    AbsMax = new Vector3(1200f, 1500f, -256f),
                },
            };

            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch") { Origin = new Vector3(-820f, 0f, 26f) },
            });
            gw.Boot("dm");
            try
            {
                Cvars.Set("bot_neural_traversal_gaze", "1");
                Cvars.Set("bot_neural_pro_strafe", "1");

                NavField field = NavFieldBaker.Bake(col, "w18_prec_gap", NavFieldIo.GeometryHash(col), hurtEnts);
                Vector3 goal = new(720f, 0f, 42f);
                NavDistanceField route = NavDistanceField.Build(field, goal);

                var ribPts = new Vector3[NeuralObservation.RouteSamples];
                var ribHaz = new float[NeuralObservation.RouteSamples];
                var ribExtra = new float[NeuralObservation.RibbonExtraFloats];

                // 1. Approach 31 qu before the lip (reachable cell with Jump=0.50 on seg 0), then step onto the
                //    overhanging rim lip (grounded on brush edge while center sits over empty gap cell -> dHere=1e9,
                //    ribbon=(-1,-1), reachable neighbor 64 qu behind on launch slab!).
                var bot = new Player
                {
                    Origin = new Vector3(-31f, 0f, 24.03125f),
                    OldOrigin = new Vector3(-31f, 0f, 24.03125f),
                    Velocity = new Vector3(540f, 0f, 0f),
                    ViewAngles = Vector3.Zero,
                    Angles = Vector3.Zero,
                    Health = 100f,
                    Mins = SpawnSystem.PlayerMins,
                    Maxs = SpawnSystem.PlayerMaxs,
                    MoveType = MoveType.Walk,
                    Solid = Solid.SlideBox,
                    Flags = EntFlags.OnGround | EntFlags.JumpReleased,
                };
                var state = default(TraversalState);
                TraversalController.Reset(ref state, bot);
                var actJump = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
                float dt = 1f / 64f;

                // Decision 0 on last reachable cell before rim: must arm required gap-jump latch.
                route.SampleCompositeCorridorAndRibbon(
                    bot.Origin, null, 320f, NeuralObservation.RouteSpacing,
                    ribPts, ribHaz, ribExtra, out Vector3 near0, out Vector3 far0, out float dHere0, isAirborne: false);
                var intent0 = MoveIntent.Idle(goal);
                intent0.Route = route;
                intent0.CorridorA = near0;
                intent0.CorridorB = far0;
                intent0.Urgency = 1f;
                intent0 = WithPrecomputedRibbon(intent0, ribPts, ribHaz, ribExtra, dHere0, hasDHere: true);

                TraversalController.BeginDecision(
                    ref state, bot, in intent0, in actJump, Vector3.UnitX, Vector3.Zero, field,
                    1.0f, 360f, false, false, false, false, false, false);
                Assert.True(state.RouteRequiresGapJump || state.RouteRequiresJumpOrTransit,
                    $"expected required jump/transit 31 qu before precision gap (dHere={dHere0:F1}, cat0={ribExtra[2]:F2})");

                // Now advance onto the overhanging rim lip (X=+8: 32x32 hull [-8..+24] is still grounded on slab X<=0,
                // while center cell X=0/32 reports dHere=Unreachable and ribbon=(-1,-1), with reachable neighbor at X=-56!).
                bot.Origin = new Vector3(8f, 0f, 24.03125f);
                bot.OldOrigin = bot.Origin;
                bot.Flags = EntFlags.OnGround | EntFlags.JumpReleased;
                var unknownExtra = new float[NeuralObservation.RibbonExtraFloats];
                for (int i = 0; i < NeuralObservation.RouteSamples; i++)
                {
                    unknownExtra[i * 4 + 2] = NeuralObservation.RibbonTransition.Unknown;
                    unknownExtra[i * 4 + 3] = 0f;
                }
                var rimIntent = MoveIntent.Idle(goal);
                rimIntent.Route = route;
                rimIntent.CorridorA = bot.Origin;
                rimIntent.CorridorB = bot.Origin;
                rimIntent.Urgency = 1f;
                rimIntent = WithPrecomputedRibbon(rimIntent, ribPts, ribHaz, unknownExtra, NavDistanceField.Unreachable, hasDHere: true);

                // Verify neighbor behind on launch slab IS reachable (matching Astra's exact non-exempt rim condition).
                Assert.True(route.DistanceAt(bot.Origin - Vector3.UnitX * 64f) < NavDistanceField.Unreachable,
                    "expected neighbor 64 qu behind precision gap rim to be reachable");

                TraversalController.BeginDecision(
                    ref state, bot, in rimIntent, in actJump, Vector3.UnitX, Vector3.Zero, field,
                    1.0625f, 360f, false, false, false, false, false, false);

                Vector3 view = Vector3.Zero;
                Vector3 move = new(360f, 0f, 0f);
                bool jmp = true;
                TraversalController.AdvanceTick(
                    ref state, bot, field, dt, 1.0625f, 360f,
                    gazeEnabled: true, proStrafeEnabled: true, shadowEnabled: false, preserveMaskedMove: false,
                    ref view, ref move, ref jmp, features: null);

                Assert.True(jmp, "required precision-gap rim takeoff MUST NOT be vetoed!");
                Assert.False(state.UnsafeHopCancelled);

                // 2. Even WITHOUT prior grace latch (cold start right on the unreachable precision-gap rim overhang),
                //    direct far-side gap-rim detection must preserve the required takeoff jump AND physics must clear the gap!
                var coldState = default(TraversalState);
                TraversalController.Reset(ref coldState, bot);
                TraversalController.BeginDecision(
                    ref coldState, bot, in rimIntent, in actJump, Vector3.UnitX, Vector3.Zero, field,
                    2.0f, 360f, false, false, false, false, false, false);
                Assert.True(coldState.RouteRequiresGapJump, "cold start on precision-gap rim toward reachable far side must set RouteRequiresGapJump");

                var physics = new PlayerPhysics();
                bool clearedAndLanded = false;
                for (int t = 0; t < 64; t++)
                {
                    float now = 2.0f + t * dt;
                    if ((t & 3) == 0 && t > 0)
                    {
                        route.SampleCompositeCorridorAndRibbon(
                            bot.Origin, null, 320f, NeuralObservation.RouteSpacing,
                            ribPts, ribHaz, ribExtra, out Vector3 nr, out Vector3 fr, out float dH, isAirborne: !bot.OnGround);
                        var stepIntent = MoveIntent.Idle(goal);
                        stepIntent.Route = route;
                        stepIntent.CorridorA = nr;
                        stepIntent.CorridorB = fr;
                        stepIntent.Urgency = 1f;
                        stepIntent = WithPrecomputedRibbon(stepIntent, ribPts, ribHaz, ribExtra, dH, hasDHere: true);
                        TraversalController.BeginDecision(
                            ref coldState, bot, in stepIntent, in actJump, Vector3.UnitX, view, field,
                            now, 360f, false, false, false, false, false, false);
                    }

                    bool j = t == 0; // single rim takeoff jump!
                    TraversalController.AdvanceTick(
                        ref coldState, bot, field, dt, now, 360f,
                        gazeEnabled: true, proStrafeEnabled: true, shadowEnabled: false, preserveMaskedMove: false,
                        ref view, ref move, ref j, features: null);
                    if (t == 0)
                    {
                        Assert.True(j, "tick 0 precision-gap rim takeoff must remain uncancelled");
                        Assert.False(coldState.UnsafeHopCancelled);
                    }
                    physics.Move(bot, new MovementInput { ViewAngles = view, MoveValues = move, FrameTime = dt, ButtonJump = j });
                    if (t > 10 && bot.OnGround && bot.Origin.X >= 256f && bot.Origin.Z >= 36f)
                    {
                        clearedAndLanded = true;
                        break;
                    }
                }
                Assert.True(clearedAndLanded, $"expected precision-gap rim takeoff to clear 256-qu gap and land on far pad (end pos={bot.Origin}, onGround={bot.OnGround})");

                // 3. After landing on reachable FlatWalk ground on the far pad, the rim grace latch must expire cleanly
                //    so subsequent cliff-edge optional speed hops are NOT weakened!
                route.SampleCompositeCorridorAndRibbon(
                    bot.Origin, null, 320f, NeuralObservation.RouteSpacing,
                    ribPts, ribHaz, ribExtra, out Vector3 nearFar, out Vector3 farFar, out float dFar, isAirborne: false);
                var landedIntent = MoveIntent.Idle(goal);
                landedIntent.Route = route;
                landedIntent.CorridorA = nearFar;
                landedIntent.CorridorB = farFar;
                landedIntent.Urgency = 1f;
                landedIntent = WithPrecomputedRibbon(landedIntent, ribPts, ribHaz, ribExtra, dFar, hasDHere: true);
                TraversalController.BeginDecision(
                    ref coldState, bot, in landedIntent, in actJump, Vector3.UnitX, view, field,
                    4.0f, 360f, false, false, false, false, false, false);
                Assert.Equal(0, coldState.RequiredGapJumpGraceTicks);

                // 4. Negative control: grazing an unreachable sheer cliff rim with NO far side across the void and
                //    NO prior required jump MUST still cancel the unsafe optional speed hop!
                var cliffBot = new Player
                {
                    Origin = new Vector3(904f, 0f, 40.03125f), // sheer back cliff of far pad, void for X > 900
                    Velocity = new Vector3(450f, 0f, 0f),
                    ViewAngles = Vector3.Zero,
                    Health = 100f,
                    Mins = SpawnSystem.PlayerMins,
                    Maxs = SpawnSystem.PlayerMaxs,
                    Flags = EntFlags.OnGround | EntFlags.JumpReleased,
                };
                var cliffState = default(TraversalState);
                TraversalController.Reset(ref cliffState, cliffBot);
                var cliffIntent = MoveIntent.Idle(new Vector3(1400f, 0f, 40f)); // pointing off sheer void cliff
                cliffIntent.Route = route;
                cliffIntent.CorridorA = cliffBot.Origin;
                cliffIntent.CorridorB = cliffBot.Origin;
                cliffIntent.Urgency = 1f;
                cliffIntent = WithPrecomputedRibbon(cliffIntent, ribPts, ribHaz, unknownExtra, NavDistanceField.Unreachable, hasDHere: true);
                TraversalController.BeginDecision(
                    ref cliffState, cliffBot, in cliffIntent, in actJump, Vector3.UnitX, Vector3.Zero, field,
                    5.0f, 360f, false, false, false, false, false, false);
                Assert.False(cliffState.RouteRequiresGapJump, "sheer cliff with no reachable far side must not claim required gap jump");
                Vector3 cv = Vector3.Zero, cm = new(360f, 0f, 0f);
                bool cjmp = true;
                TraversalController.AdvanceTick(
                    ref cliffState, cliffBot, field, dt, 5.0f, 360f,
                    gazeEnabled: true, proStrafeEnabled: true, shadowEnabled: false, preserveMaskedMove: false,
                    ref cv, ref cm, ref cjmp, features: null);
                Assert.False(cjmp, "sheer cliff rim hop with no far platform MUST still be cancelled!");
                Assert.True(cliffState.UnsafeHopCancelled);
                _out.WriteLine($"W18-C Finding #5 precision-gap rim verified: cleared to {bot.Origin}, sheer cliff still cancelled");
            }
            finally
            {
                gw.Shutdown();
            }
        }
        finally
        {
            ResetWave18Cvars();
        }
    }

    // =============================================================================================
    // Astra Audit Finding #6: Low-ceiling hull headroom along jump/airborne arcs (channels 576..599)
    // =============================================================================================

    [Fact]
    public void W18_B_LowCeilingJumpArc_RejectsFalseSafeLanding_MatchesPhysics_ZeroAllocsAndLatency()
    {
        static CollisionWorld BuildCeilingGapWorld(float ceilingZ, bool includePitFloor, bool ceilingOverStartLedge)
        {
            var col = new CollisionWorld();
            // 144-unit gap (x = 64..208)
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(64f, 256f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(208f, -256f, -64f), new Vector3(640f, 256f, 0f), SuperContents.Solid));
            if (includePitFloor)
                col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -576f), new Vector3(640f, 256f, -512f), SuperContents.Solid));
            float ceilMinX = ceilingOverStartLedge ? -256f : 64f;
            col.AddBrush(Brush.FromBox(new Vector3(ceilMinX, -256f, ceilingZ), new Vector3(640f, 256f, ceilingZ + 32f), SuperContents.Solid));
            col.BuildGrid();
            return col;
        }

        Vector3 startOrigin = new(32f, 0f, 24.03125f);
        Vector3 startVel = new(400f, 0f, 0f);
        const float gravity = 800f;
        const float jumpVel = 260f;
        const float maxSpeed = 360f;

        // 1. Verify ground-truth PlayerPhysics.Move at 64 Hz for BOTH ceiling z=76 (falls into pit) and z=128 (lands safely).
        foreach ((float ceilZ, bool expectSafeLand) in new[] { (76f, false), (128f, true) })
        {
            CollisionWorld col = BuildCeilingGapWorld(ceilZ, includePitFloor: true, ceilingOverStartLedge: true);
            var gw = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch") { Origin = startOrigin },
            });
            gw.Boot("dm");
            try
            {
                var p = new Player
                {
                    Origin = startOrigin,
                    OldOrigin = startOrigin,
                    Velocity = startVel,
                    ViewAngles = Vector3.Zero,
                    Angles = Vector3.Zero,
                    Mins = SpawnSystem.PlayerMins,
                    Maxs = SpawnSystem.PlayerMaxs,
                    MoveType = MoveType.Walk,
                    Solid = Solid.SlideBox,
                    Health = 100f,
                    Flags = EntFlags.OnGround | EntFlags.JumpReleased,
                };
                var phys = new PlayerPhysics();
                const float dt = 1f / 64f;
                for (int t = 0; t < 64; t++)
                {
                    phys.Move(p, new MovementInput
                    {
                        ViewAngles = Vector3.Zero,
                        MoveValues = new Vector3(maxSpeed, 0f, 0f),
                        FrameTime = dt,
                        ButtonJump = t == 0,
                    });
                    if (t > 8 && p.OnGround)
                        break;
                }

                if (expectSafeLand)
                {
                    Assert.True(p.OnGround && p.Origin.X >= 208f && MathF.Abs(p.Origin.Z - 24.03125f) < 1f,
                        $"PlayerPhysics control ceiling z={ceilZ} should land safely on far ledge, got pos={p.Origin}, og={p.OnGround}");
                }
                else
                {
                    Assert.True(p.Origin.Z < -128f,
                        $"PlayerPhysics low ceiling z={ceilZ} should bonk and drop into pit, got pos={p.Origin}, og={p.OnGround}");
                }
                _out.WriteLine($"Finding #6 PlayerPhysics 64Hz ceiling z={ceilZ}: endPos={p.Origin}, onGround={p.OnGround}");
            }
            finally
            {
                gw.Shutdown();
            }
        }

        // 2. Verify NavField.SampleLandingAndClearance channel 588 (dest[12..15]) across:
        //    (a) Astra's exact full-ceiling + pit-floor (-512) repro: z=76 vs z=128
        //    (b) Gap-only overhead lintel (open sky over start ledge, ceiling over x=64..640) + pit-floor (-512): z=76 vs z=128
        //    (c) Pure void under ceiling (no pit floor): z=76 vs z=128
        var landing76 = new float[NeuralObservation.LandingFloats];
        var landing128 = new float[NeuralObservation.LandingFloats];
        foreach ((string label, bool includePit, bool overStart) in new[]
        {
            ("exact-full-ceiling-pit512", true, true),
            ("gap-lintel-pit512", true, false),
            ("full-ceiling-pure-void", false, true),
        })
        {
            CollisionWorld col76 = BuildCeilingGapWorld(76f, includePit, overStart);
            NavField field76 = NavFieldBaker.Bake(col76, $"w18_ceil76_{label}", NavFieldIo.GeometryHash(col76));
            field76.SampleLandingAndClearance(
                startOrigin, startVel, onGround: true, isDucked: false,
                gravity, jumpVel, maxSpeed, Vector3.UnitX, landing76);

            CollisionWorld col128 = BuildCeilingGapWorld(128f, includePit, overStart);
            NavField field128 = NavFieldBaker.Bake(col128, $"w18_ceil128_{label}", NavFieldIo.GeometryHash(col128));
            field128.SampleLandingAndClearance(
                startOrigin, startVel, onGround: true, isDucked: false,
                gravity, jumpVel, maxSpeed, Vector3.UnitX, landing128);

            _out.WriteLine(
                $"Finding #6 [{label}] ch588: z=76 -> ({landing76[12]:F2}, t={landing76[13]:F4}, relZ={landing76[14]:F3}, lat={landing76[15]:F2}) | " +
                $"z=128 -> ({landing128[12]:F2}, t={landing128[13]:F4}, relZ={landing128[14]:F3}, lat={landing128[15]:F2})");

            Assert.True(landing76[12] <= -0.5f,
                $"{label}: ceiling z=76 MUST report hazardous/blocked (<= -0.5f), NOT false-safe (+1.0f); got {landing76[12]}");
            Assert.Equal(1f, landing128[12]);
            Assert.InRange(landing128[13], 0.55f, 0.75f);
            Assert.InRange(landing128[14], -0.05f, 0.05f);
            Assert.Equal(1f, landing128[15]);
        }

        // 3. Flat low-ceiling hallway (no gap, ceiling z=76): ceiling bonk lands safely back on the flat floor quickly!
        {
            var flatLowCol = new CollisionWorld();
            flatLowCol.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(640f, 256f, 0f), SuperContents.Solid));
            flatLowCol.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, 76f), new Vector3(640f, 256f, 108f), SuperContents.Solid));
            flatLowCol.BuildGrid();
            NavField flatLowField = NavFieldBaker.Bake(flatLowCol, "w18_flat_low76", NavFieldIo.GeometryHash(flatLowCol));
            var flatBuf = new float[NeuralObservation.LandingFloats];
            flatLowField.SampleLandingAndClearance(
                startOrigin, startVel, onGround: true, isDucked: false,
                gravity, jumpVel, maxSpeed, Vector3.UnitX, flatBuf);
            Assert.Equal(1f, flatBuf[12]);
            Assert.True(flatBuf[13] < 0.35f, $"low-ceiling flat hallway bonk should land back early (<0.35s), got {flatBuf[13]:F4}s");
        }

        // 4. Verify 0 B allocations and <= 3.0 us build latency for all 32 landing channels on the ceiling-gap fields!
        {
            CollisionWorld col76 = BuildCeilingGapWorld(76f, includePitFloor: true, ceilingOverStartLedge: true);
            NavField field76 = NavFieldBaker.Bake(col76, "w18_perf_ceil76", NavFieldIo.GeometryHash(col76));
            CollisionWorld col128 = BuildCeilingGapWorld(128f, includePitFloor: true, ceilingOverStartLedge: true);
            NavField field128 = NavFieldBaker.Bake(col128, "w18_perf_ceil128", NavFieldIo.GeometryHash(col128));
            var perfBuf = new float[NeuralObservation.LandingFloats];

            for (int i = 0; i < 4_000; i++)
            {
                field76.SampleLandingAndClearance(startOrigin, startVel, true, false, gravity, jumpVel, maxSpeed, Vector3.UnitX, perfBuf);
                field128.SampleLandingAndClearance(startOrigin, startVel, true, false, gravity, jumpVel, maxSpeed, Vector3.UnitX, perfBuf);
            }
            System.Threading.Thread.Sleep(120);
            for (int i = 0; i < 4_000; i++)
            {
                field76.SampleLandingAndClearance(startOrigin, startVel, true, false, gravity, jumpVel, maxSpeed, Vector3.UnitX, perfBuf);
                field128.SampleLandingAndClearance(startOrigin, startVel, true, false, gravity, jumpVel, maxSpeed, Vector3.UnitX, perfBuf);
            }

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2_000; i++)
            {
                field76.SampleLandingAndClearance(startOrigin, startVel, true, false, gravity, jumpVel, maxSpeed, Vector3.UnitX, perfBuf);
                field128.SampleLandingAndClearance(startOrigin, startVel, true, false, gravity, jumpVel, maxSpeed, Vector3.UnitX, perfBuf);
            }
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.Equal(0, allocBytes);

            const int iters = 10_000;
            var sw76 = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
                field76.SampleLandingAndClearance(startOrigin, startVel, true, false, gravity, jumpVel, maxSpeed, Vector3.UnitX, perfBuf);
            sw76.Stop();
            double us76 = sw76.Elapsed.TotalMilliseconds * 1000.0 / iters;

            var sw128 = Stopwatch.StartNew();
            for (int i = 0; i < iters; i++)
                field128.SampleLandingAndClearance(startOrigin, startVel, true, false, gravity, jumpVel, maxSpeed, Vector3.UnitX, perfBuf);
            sw128.Stop();
            double us128 = sw128.Elapsed.TotalMilliseconds * 1000.0 / iters;

            _out.WriteLine($"Finding #6 landing(32) perf: z=76 {us76:F3} us/call, z=128 {us128:F3} us/call, {allocBytes} B allocs");
#if !DEBUG
            Assert.True(us76 <= 3.0, $"expected z=76 landing build <= 3.0 us, got {us76:F3} us");
            Assert.True(us128 <= 3.0, $"expected z=128 landing build <= 3.0 us, got {us128:F3} us");
#endif
        }
    }
}
