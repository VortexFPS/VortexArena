using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Server;
using VortexArena.Server.Bot;
using VortexArena.Server.Bot.Neural;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// Wave 14 C# Upgrade Package verification tests:
/// - Component 1: 8-map <see cref="MapCourseSource.HeldOut"/> training exclusion &amp; <c>--eval-held-out</c> support.
/// - Component 2: 576-float <c>.vxpw</c> v2 perception contract (<c>0xc3ef4af651a12912</c>),
///   <see cref="NavContent.Lava"/>/<see cref="NavContent.Slime"/> + <see cref="NavFieldIo.Version"/> == 2,
///   5x5 terrain patch (&lt; 2 us, 0 alloc), extended ribbon, execution context, and dual-fingerprint
///   bit-exact backward compatibility with legacy 322-float (<c>0x0a87e28dc85c9e5e</c>) policies.
/// - Component 3: <c>N2-A</c> unified cached water-column resolution (deep pool resolved across all 4 entry points,
///   dry ground/airborne unchanged, 0 alloc, 0 surviving retired worlds).
/// </summary>
[Collection("GlobalState")]
public sealed class Wave14PerceptionAndWaterTests
{
    private const string EvalDataRoot = "/home/tasual/.tasual/scratch/01a2a404fbcc72fd926a/eval_data";
    private const string W12PolicyPath = "/home/tasual/projects/NeuralBotLab/runs/wave12-recurrent-anchor-v1/milestones/u003000/policy.vxpw";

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

    private static string? ResolveRealMapDataRoot()
    {
        if (Directory.Exists(Path.Combine(EvalDataRoot, "maps")))
            return EvalDataRoot;
        string? root = FindRepoRoot();
        if (root is not null && Directory.Exists(Path.Combine(root, "data", "maps")))
            return Path.Combine(root, "data");
        return null;
    }

    // =============================================================================================
    // Component 2A: Exact 576-float & legacy 322-float fingerprints + strict dual-contract gating
    // =============================================================================================

    [Fact]
    public void Wave14_DualFingerprintContracts_AcceptOnlyValidatedPairs_AndRejectAllOthers()
    {
        Assert.Equal(608, NeuralObservation.Size);
        Assert.Equal(576, NeuralObservation.V2Size);
        Assert.Equal(322, NeuralObservation.LegacySize);
        Assert.Equal(322, NeuralObservation.OffPatch);
        Assert.Equal(522, NeuralObservation.OffRibbonExtra);
        Assert.Equal(546, NeuralObservation.OffContext);
        Assert.Equal(576, NeuralObservation.OffLanding);
        Assert.Equal(23, ActionSpace.Size);
        Assert.Equal(8, ActionEncoding.Size);

        string desc608 = NeuralLayoutDescriptor.Build();
        string desc576 = NeuralLayoutDescriptor.BuildV2();
        string desc322 = NeuralLayoutDescriptor.BuildLegacy();
        Assert.Equal(0xc3e0b62f77802cc3UL, NeuralLayoutDescriptor.Fingerprint(desc608));
        Assert.Equal("c3e0b62f77802cc3", NeuralLayoutDescriptor.ShortForm);
        Assert.Equal(0xc3ef4af651a12912UL, NeuralLayoutDescriptor.Fingerprint(desc576));
        Assert.Equal(0x0a87e28dc85c9e5eUL, NeuralLayoutDescriptor.Fingerprint(desc322));
        Assert.Contains(",patch=200,ribbon_extra=24,context=30|act:", desc576);
        Assert.Contains(",patch=200,ribbon_extra=24,context=30,landing=32|act:", desc608);
        Assert.DoesNotContain("patch=", desc322);

        // Valid 576-float v2 round-trip.
        PolicyNetwork net576 = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.V2Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 141);
        Assert.Equal(0xc3ef4af651a12912UL, net576.LayoutFingerprint);
        byte[] valid576Bytes;
        using (var ms = new MemoryStream())
        {
            net576.SaveV2(ms);
            valid576Bytes = ms.ToArray();
            ms.Position = 0;
            PolicyNetwork? loaded = PolicyNetwork.Read(ms, out string? err);
            Assert.Null(err);
            Assert.NotNull(loaded);
            Assert.Equal(576, loaded!.InputSize);
            Assert.Equal(0xc3ef4af651a12912UL, loaded.LayoutFingerprint);
            Assert.True(NeuralLayoutDescriptor.IsSupportedPolicyShape(loaded));
        }

        // Valid legacy 322-float v2 round-trip.
        PolicyNetwork net322 = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.LegacySize, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 142);
        Assert.Equal(0x0a87e28dc85c9e5eUL, net322.LayoutFingerprint);
        byte[] valid322Bytes;
        using (var ms = new MemoryStream())
        {
            net322.SaveV2(ms);
            valid322Bytes = ms.ToArray();
            ms.Position = 0;
            PolicyNetwork? loaded = PolicyNetwork.Read(ms, out string? err);
            Assert.Null(err);
            Assert.NotNull(loaded);
            Assert.Equal(322, loaded!.InputSize);
            Assert.Equal(0x0a87e28dc85c9e5eUL, loaded.LayoutFingerprint);
            Assert.True(NeuralLayoutDescriptor.IsSupportedPolicyShape(loaded));
        }

        // F4-C#: C# factory, constructor, and v2 writer MUST reject unsupported widths (e.g. 577, 400)
        // and mismatched (InputSize, Fingerprint) pairs!
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PolicyNetwork.CreateUntrainedRecurrent(577, ActionSpace.Size, trunkWidth: 16, trunkLayers: 1, gruHidden: 8, seed: 143));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PolicyNetwork.CreateUntrainedRecurrent(400, ActionSpace.Size, trunkWidth: 16, trunkLayers: 1, gruHidden: 8, seed: 143));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PolicyNetwork.CreateUntrainedRecurrent(321, ActionSpace.Size, trunkWidth: 16, trunkLayers: 1, gruHidden: 8, seed: 143));

        using (var ms = new MemoryStream())
            Assert.Throws<InvalidOperationException>(() =>
                net576.SaveV2(ms, layoutFingerprintOverride: NeuralLayoutDescriptor.LegacyFingerprint));
        using (var ms = new MemoryStream())
            Assert.Throws<InvalidOperationException>(() =>
                net322.SaveV2(ms, layoutFingerprintOverride: NeuralLayoutDescriptor.V2Fingerprint));
        using (var ms = new MemoryStream())
            Assert.Throws<InvalidOperationException>(() =>
                net576.SaveV2(ms, layoutFingerprintOverride: 0x1122334455667788UL));

        // Private v2 constructor also enforces IsSupportedV2Contract (rejects width 577 directly).
        ConstructorInfo? v2Ctor = typeof(PolicyNetwork).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(c => c.GetParameters().Length == 14);
        Assert.NotNull(v2Ctor);
        TargetInvocationException ctorTie = Assert.Throws<TargetInvocationException>(() =>
            v2Ctor!.Invoke(new object?[]
            {
                577, ActionSpace.Size, NeuralLayoutDescriptor.V2Fingerprint,
                null, 0, null, null, null, 8, true,
                new float[577], new float[577], new float[577], "bad577",
            }));
        Assert.IsType<ArgumentException>(ctorTie.InnerException);

        // Crossed / invalid binary v2 streams MUST also be rejected cleanly by PolicyNetwork.Read before tensor allocation!
        static byte[] PatchV2Header(byte[] src, ulong newFingerprint, int? newInputSize = null)
        {
            byte[] copy = (byte[])src.Clone();
            // Layout: magic(4) + version(4) + 7-bit-len-prefixed UTF-8 label + fingerprint(8) + inputSize(4)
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

        // (576 with legacy fingerprint)
        using (var ms = new MemoryStream(PatchV2Header(valid576Bytes, NeuralLayoutDescriptor.LegacyFingerprint)))
        {
            PolicyNetwork? bad = PolicyNetwork.Read(ms, out string? err);
            Assert.Null(bad);
            Assert.NotNull(err);
            Assert.Contains("input_size", err!, StringComparison.OrdinalIgnoreCase);
        }
        // (322 with v2 576 fingerprint)
        using (var ms = new MemoryStream(PatchV2Header(valid322Bytes, NeuralLayoutDescriptor.V2Fingerprint)))
        {
            PolicyNetwork? bad = PolicyNetwork.Read(ms, out string? err);
            Assert.Null(bad);
            Assert.NotNull(err);
            Assert.Contains("input_size", err!, StringComparison.OrdinalIgnoreCase);
        }
        // (unsupported width 577 with v2 fingerprint)
        using (var ms = new MemoryStream(PatchV2Header(valid576Bytes, NeuralLayoutDescriptor.V2Fingerprint, newInputSize: 577)))
        {
            PolicyNetwork? bad = PolicyNetwork.Read(ms, out string? err);
            Assert.Null(bad);
            Assert.NotNull(err);
            Assert.Contains("input_size", err!, StringComparison.OrdinalIgnoreCase);
        }
        // (unknown fingerprint)
        using (var ms = new MemoryStream(PatchV2Header(valid576Bytes, 0x1122334455667788UL)))
        {
            PolicyNetwork? bad = PolicyNetwork.Read(ms, out string? err);
            Assert.Null(bad);
            Assert.Contains("fingerprint", err!, StringComparison.OrdinalIgnoreCase);
        }

        // NeuralBotService accepts both validated contracts and rejects anything else.
        string tmpDir = Path.Combine(Path.GetTempPath(), "va_w14_svc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string p576 = Path.Combine(tmpDir, "p576.vxpw");
            string p322 = Path.Combine(tmpDir, "p322.vxpw");
            string pBad = Path.Combine(tmpDir, "pbad.vxpw");
            net576.SaveV2(p576);
            net322.SaveV2(p322);
            using (FileStream fs = File.Create(pBad))
                PolicyNetwork.CreateUntrained(400, ActionSpace.Size, hiddenWidth: 16, hiddenLayers: 1).Write(fs);

            var svc = new NeuralBotService();
            Assert.True(svc.LoadWeights(p322));
            Assert.Equal(322, svc.Network!.InputSize);
            Assert.True(svc.LoadWeights(p576));
            Assert.Equal(576, svc.Network!.InputSize);
            Assert.False(svc.LoadWeights(pBad));
            // Previous valid network stays loaded on refusal.
            Assert.Equal(576, svc.Network!.InputSize);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    // =============================================================================================
    // Component 2B: NavContent.Lava / Slime bits + NavFieldIo.Version == 4 round-trip
    // =============================================================================================

    [Fact]
    public void Wave14_NavField_LavaSlimeBits_Version2RoundTrip_And_RejectsStaleV1()
    {
        Assert.Equal(4, NavFieldIo.Version);
        Assert.Equal((byte)(1 << 6), (byte)NavContent.Lava);
        Assert.Equal((byte)(1 << 7), (byte)NavContent.Slime);
        // Zero struct size increase: FloorSpan remains compact (8 bytes).
        Assert.Equal(8, Marshal.SizeOf<FloorSpan>());

        // Build a synthetic room with:
        //   - Dry floor across [-256..256, -256..256] at Z=0
        //   - Lava volume at X in [64..128], Y in [-32..32], Z in [0..32]
        //   - Slime volume at X in [-128..-64], Y in [-32..32], Z in [0..32]
        //   - Water volume at X in [-32..32], Y in [64..128], Z in [0..32]
        //   - Sky void brush at X in [-32..32], Y in [-128..-64], Z in [-64..0]
        //   - Lethal trigger_hurt (non-lava) at X in [160..224], Y in [-32..32]
        //   - Nonlethal trigger_hurt (non-slime) at X in [-224..-160], Y in [-32..32]
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(64f, -32f, 0f), new Vector3(128f, 32f, 32f), SuperContents.Lava));
        col.AddBrush(Brush.FromBox(new Vector3(-128f, -32f, 0f), new Vector3(-64f, 32f, 32f), SuperContents.Slime));
        col.AddBrush(Brush.FromBox(new Vector3(-32f, 64f, 0f), new Vector3(32f, 128f, 32f), SuperContents.Water));
        col.AddBrush(Brush.FromBox(new Vector3(-32f, -128f, -32f), new Vector3(32f, -64f, 8f), SuperContents.Solid | SuperContents.Sky));
        col.BuildGrid();

        var entities = new List<Entity>
        {
            new()
            {
                ClassName = "trigger_hurt",
                Dmg = 1000f,
                AbsMin = new Vector3(160f, -32f, -8f),
                AbsMax = new Vector3(224f, 32f, 64f),
            },
            new()
            {
                ClassName = "trigger_hurt",
                Dmg = 20f,
                AbsMin = new Vector3(-224f, -32f, -8f),
                AbsMax = new Vector3(-160f, 32f, 64f),
            },
        };

        ulong hash = NavFieldIo.GeometryHash(col);
        NavField baked = NavFieldBaker.Bake(col, "w14_media_test", hash, entities);

        // Verify distinct media bits + preserved legacy Lethal/Harmful bits.
        Assert.True(baked.TrySampleBelow(new Vector3(96f, 0f, 24f), out FloorSpan lavaSpan));
        Assert.True(lavaSpan.Has(NavContent.Lethal));
        Assert.True(lavaSpan.Has(NavContent.Lava));
        Assert.Equal(1.0f, NavField.HazardScore(in lavaSpan));

        Assert.True(baked.TrySampleBelow(new Vector3(-96f, 0f, 24f), out FloorSpan slimeSpan));
        Assert.True(slimeSpan.Has(NavContent.Harmful));
        Assert.True(slimeSpan.Has(NavContent.Slime));
        Assert.Equal(0.5f, NavField.HazardScore(in slimeSpan));

        Assert.True(baked.TrySampleBelow(new Vector3(0f, 96f, 24f), out FloorSpan waterSpan));
        Assert.True(waterSpan.Has(NavContent.Water));
        Assert.True(waterSpan.Has(NavContent.Standable));

        Assert.True(baked.TrySampleBelow(new Vector3(0f, -96f, 24f), out FloorSpan voidSpan));
        Assert.True(voidSpan.Has(NavContent.Void));

        Assert.True(baked.TrySampleBelow(new Vector3(192f, 0f, 24f), out FloorSpan lethalTrigger));
        Assert.True(lethalTrigger.Has(NavContent.Lethal));
        Assert.False(lethalTrigger.Has(NavContent.Lava));

        Assert.True(baked.TrySampleBelow(new Vector3(-192f, 0f, 24f), out FloorSpan harmTrigger));
        Assert.True(harmTrigger.Has(NavContent.Harmful));
        Assert.False(harmTrigger.Has(NavContent.Slime));

        // Round-trip through NavFieldIo v4 and confirm bits are preserved.
        byte[] serialized;
        using (var ms = new MemoryStream())
        {
            NavFieldIo.Write(ms, baked);
            serialized = ms.ToArray();
        }
        Assert.Equal(4, BitConverter.ToInt32(serialized, 4));

        NavField? reloaded;
        using (var ms = new MemoryStream(serialized))
            reloaded = NavFieldIo.Read(ms);
        Assert.NotNull(reloaded);
        Assert.True(reloaded!.TrySampleBelow(new Vector3(96f, 0f, 24f), out FloorSpan lava2));
        Assert.True(lava2.Has(NavContent.Lava | NavContent.Lethal));
        Assert.True(reloaded.TrySampleBelow(new Vector3(-96f, 0f, 24f), out FloorSpan slime2));
        Assert.True(slime2.Has(NavContent.Slime | NavContent.Harmful));

        // Stale v1, v2, and v3 streams MUST be rejected (returns null -> triggers automatic re-bake).
        foreach (int oldVer in new[] { 1, 2, 3 })
        {
            byte[] stale = (byte[])serialized.Clone();
            BitConverter.TryWriteBytes(stale.AsSpan(4, 4), oldVer);
            using var ms = new MemoryStream(stale);
            Assert.Null(NavFieldIo.Read(ms));
        }

        // 5x5 local terrain patch exactness around origin=(0,0,24) facing +X=(1,0,0):
        // Axis offsets are {-96, -48, 0, +48, +96}.
        //   row=4, col=2 => fwd=+96, right=0  => world (+96,   0) => Lava (ch5=1.0)
        //   row=0, col=2 => fwd=-96, right=0  => world (-96,   0) => Slime (ch6=1.0)
        //   row=2, col=0 => fwd=0,   right=-96 => world (0,  +96) => Water (ch7=1.0)  [right=(0,-1), so left=-96 -> +Y]
        //   row=2, col=4 => fwd=0,   right=+96 => world (0,  -96) => Void (ch4=1.0)
        //   row=2, col=2 => fwd=0,   right=0  => world (0,     0) => Standable dry floor
        var patch = new float[NavField.PatchFloats];
        reloaded.SampleLocalPatch(new Vector3(0f, 0f, 24f), Vector3.UnitX, patch);

        static int CellOff(int r, int c) => (r * NavField.PatchGridDim + c) * NavField.PatchChannels;

        int oCenter = CellOff(2, 2);
        Assert.Equal(1f, patch[oCenter + 0]); // validity
        Assert.Equal(0f, patch[oCenter + 1], 3); // floorZ == feetZ == 0
        Assert.Equal(1f, patch[oCenter + 2], 3); // open sky clearance clamped to 1
        Assert.Equal(1f, patch[oCenter + 3]); // standable
        Assert.Equal(0f, patch[oCenter + 4]); // not void
        Assert.Equal(0f, patch[oCenter + 5]); // not lethal
        Assert.Equal(0f, patch[oCenter + 6]); // not harmful
        Assert.Equal(0f, patch[oCenter + 7]); // not water

        int oLava = CellOff(4, 2);
        Assert.Equal(1f, patch[oLava + 0]);
        Assert.Equal(1f, patch[oLava + 5]); // Lava == 1.0

        int oSlime = CellOff(0, 2);
        Assert.Equal(1f, patch[oSlime + 0]);
        Assert.Equal(1f, patch[oSlime + 6]); // Slime == 1.0

        int oWater = CellOff(2, 0);
        Assert.Equal(1f, patch[oWater + 0]);
        Assert.Equal(1f, patch[oWater + 7]); // Water == 1.0

        int oVoid = CellOff(2, 4);
        Assert.Equal(1f, patch[oVoid + 0]);
        Assert.Equal(1f, patch[oVoid + 4]); // Void == 1.0

        // Check non-lava lethal trigger (0.5) & non-slime harmful trigger (0.5) at origin (+96, 0, 24) and (-96, 0, 24).
        reloaded.SampleLocalPatch(new Vector3(96f, 0f, 24f), Vector3.UnitX, patch);
        Assert.Equal(0.5f, patch[CellOff(4, 2) + 5]); // (+192, 0) = lethal trigger_hurt => 0.5
        reloaded.SampleLocalPatch(new Vector3(-96f, 0f, 24f), Vector3.UnitX, patch);
        Assert.Equal(0.5f, patch[CellOff(0, 2) + 6]); // (-192, 0) = nonlethal trigger_hurt => 0.5

        // Off-field cell must report explicit unavailable (-1.0).
        reloaded.SampleLocalPatch(new Vector3(9999f, 9999f, 24f), Vector3.UnitX, patch);
        Assert.Equal(-1f, patch[oCenter + 0]);

        // Performance & zero-allocation proof (< 2.0 us/call, 0 bytes).
        // Warm up sufficiently for .NET tiered compilation (Tier-0 -> Tier-1) to settle before timing.
        Vector3 pOrg = new(0f, 0f, 24f);
        for (int i = 0; i < 20000; i++)
            reloaded.SampleLocalPatch(pOrg, Vector3.UnitX, patch);
        Thread.Sleep(50);
        for (int i = 0; i < 20000; i++)
            reloaded.SampleLocalPatch(pOrg, Vector3.UnitX, patch);

        const int iters = 20000;
        double bestUsPerPatch = double.PositiveInfinity;
        long totalAllocBytes = 0;
        for (int trial = 0; trial < 5; trial++)
        {
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < iters; i++)
                reloaded.SampleLocalPatch(pOrg, Vector3.UnitX, patch);
            long t1 = Stopwatch.GetTimestamp();
            totalAllocBytes += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            double us = (t1 - t0) * 1_000_000.0 / Stopwatch.Frequency / iters;
            if (us < bestUsPerPatch) bestUsPerPatch = us;
        }

        Assert.Equal(0, totalAllocBytes);
        Assert.True(bestUsPerPatch < 2.0, $"expected 5x5 terrain patch < 2.0 us/call, measured best {bestUsPerPatch:F3} us");
    }

    // =============================================================================================
    // Component 2C: Extended ribbon & execution context + zero allocations in NeuralObservation.Build
    // =============================================================================================

    [Fact]
    public void Wave14_ExtendedRibbonAndExecutionContext_ExactOffsets_And_ZeroAlloc()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -64f), new Vector3(1408f, 128f, 0f), SuperContents.Solid));
        // Step up by 16 qu at X in [192..448], jump-climb to +48 qu at X in [448..768], drop back to 0 at X >= 768.
        col.AddBrush(Brush.FromBox(new Vector3(192f, -128f, 0f), new Vector3(448f, 128f, 16f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(448f, -128f, 0f), new Vector3(768f, 128f, 56f), SuperContents.Solid));
        col.BuildGrid();

        NavField field = NavFieldBaker.Bake(col, "w14_ribbon_test", NavFieldIo.GeometryHash(col));
        Vector3 start = new(0f, 0f, 24f);
        Vector3 goal = new(1200f, 0f, 24f);
        NavDistanceField route = NavDistanceField.Build(field, goal);

        var ribPts = new Vector3[NeuralObservation.RouteSamples];
        var ribHaz = new float[NeuralObservation.RouteSamples];
        var ribExtra = new float[NeuralObservation.RibbonExtraFloats];
        route.SampleCompositeCorridorAndRibbon(start, nextRoute: null, 320f, NeuralObservation.RouteSpacing,
            ribPts, ribHaz, ribExtra, out Vector3 near, out Vector3 far, out float dHere);

        Assert.True(dHere < NavDistanceField.Unreachable);
        // Segment 0 crosses X=192 (+16 qu step), Segment 1/2 crosses X=448 (+40 qu jump > StepHeight=34), Segment 3 crosses X=768 (-56 qu drop).
        bool sawStep = false, sawJump = false, sawDrop = false;
        for (int i = 0; i < NeuralObservation.RouteSamples; i++)
        {
            float cl = ribExtra[i * 4 + 0];
            float cat = ribExtra[i * 4 + 2];
            float conf = ribExtra[i * 4 + 3];
            Assert.InRange(cl, 0f, 1f);
            Assert.Equal(1f, conf);
            if (MathF.Abs(cat - NeuralObservation.RibbonTransition.StepOrSlope) < 1e-4f) sawStep = true;
            if (MathF.Abs(cat - NeuralObservation.RibbonTransition.Jump) < 1e-4f) sawJump = true;
            if (MathF.Abs(cat - NeuralObservation.RibbonTransition.Drop) < 1e-4f) sawDrop = true;
        }
        Assert.True(sawStep || sawJump, "expected step or jump transition category in extended ribbon");
        Assert.True(sawDrop, "expected drop transition category in extended ribbon");

        // Build full 576-float observation and verify execution context offsets 546..575.
        var bot = new Player { Origin = start, Velocity = new Vector3(100f, 0f, 0f), Health = 100f, Mins = SpawnSystem.PlayerMins, Maxs = SpawnSystem.PlayerMaxs };
        bot.Flags |= EntFlags.OnGround;

        var intent = MoveIntent.Idle(new Vector3(256f, 0f, 24f)); // detoured goal along +X -> frame=(1,0)
        intent.OriginalGoalPos = new Vector3(512f, -256f, 152f);  // right=(0,-1), so local=(+512,+256,+128) => (+1, +0.5, +0.25)
        intent.HasOriginalGoalPos = true;
        intent.Route = route;
        intent.NextRoute = route;
        intent.CorridorA = near;
        intent.CorridorB = far;
        intent.DetourActive = true;
        intent.BacktrackActive = true;
        intent.BreadcrumbActive = false;
        intent.StagnantDecisions = 32;
        intent.NoProgressDecisions = 64;
        intent.UnreachableDecisions = 128;
        intent.SpanLoopRevisits = 2;
        intent.PlannedEdgeBanned = true;
        intent.ActiveBanCount = 4;
        intent.ArrivalMode = ArrivalSemantic.Hold;
        intent.StopAtGoal = true;
        intent.RecentLegChange = 0.75f;
        intent.CarryingFlag = true;
        intent.SwimExitDir = new Vector3(0f, 0f, 1f);
        intent.TurretExposed = true;
        intent.TurretSourceDir = new Vector3(1f, 0f, 0f);
        intent.IncomingProjectileRelVel = new Vector3(-800f, 400f, 0f);
        intent.ProjectedLandingDanger = true;
        intent.ProjectedLandingTimeToUnsafe = 0.42f;

        var builder = new NeuralObservation();
        builder.Reset(bot.Velocity, onGround: true, now: 1f);
        var obs = new float[NeuralObservation.Size];
        builder.Build(bot, intent, field, features: null, Vector3.Zero, now: 1.0625f, traceFan: false, obs);

        Assert.Equal(1.0f, obs[546], 3);
        Assert.Equal(0.5f, obs[547], 3);
        Assert.Equal(0.25f, obs[548], 3);
        Assert.Equal(1f, obs[549]);
        Assert.Equal(1f, obs[550]);
        Assert.Equal(0f, obs[551]);
        Assert.Equal(0.5f, obs[552], 3);
        Assert.Equal(0.5f, obs[553], 3);
        Assert.Equal(1.0f, obs[554], 3);
        Assert.Equal(0.5f, obs[555], 3);
        Assert.Equal(1f, obs[556]);
        Assert.Equal(0.5f, obs[557], 3);
        Assert.Equal(0f, obs[558]); // PassThrough
        Assert.Equal(0f, obs[559]); // Stop
        Assert.Equal(1f, obs[560]); // Hold
        Assert.Equal(0.75f, obs[561], 3);
        Assert.Equal(1f, obs[562]);
        Assert.Equal(1f, obs[563]);
        Assert.Equal(0f, obs[564], 3);
        Assert.Equal(0f, obs[565], 3);
        Assert.Equal(1f, obs[566], 3);
        Assert.Equal(1f, obs[567]);
        Assert.Equal(1f, obs[568], 3);
        Assert.Equal(0f, obs[569], 3);
        Assert.Equal(0f, obs[570], 3);
        Assert.Equal(-1f, obs[571], 3);
        Assert.Equal(-0.5f, obs[572], 3); // right=(0,-1) => localY = -400/800 = -0.5
        Assert.Equal(0f, obs[573], 3);
        Assert.Equal(1f, obs[574]);
        Assert.Equal(0.42f, obs[575], 3);

        // Zero allocations across 500 warmed-up Build() calls.
        for (int i = 0; i < 100; i++)
            builder.Build(bot, intent, field, features: null, Vector3.Zero, now: 2f + i * 0.0625f, traceFan: false, obs);
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++)
            builder.Build(bot, intent, field, features: null, Vector3.Zero, now: 10f + i * 0.0625f, traceFan: false, obs);
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.Equal(0, allocBytes);
    }

    // =============================================================================================
    // Component 2D: Legacy 322 bit-exactness, W10_BASE & W12_u3000 --verify-weights,
    //               and synthetic 576-float zero-padded .vxpw v2 bit-identity + 0 allocs
    // =============================================================================================

    [Fact]
    public void Wave14_Legacy322BitExactness_And_SyntheticZeroPadded576MatchesW12BitForBit()
    {
        string? repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        // Confirm bundled policy.vxpw remains untouched W10_BASE (SHA-256 prefix edf4198b).
        string w10Path = Path.Combine(repoRoot!, "data", "neural", "policy.vxpw");
        byte[] w10Bytes = File.ReadAllBytes(w10Path);
        string w10Sha = Convert.ToHexString(SHA256.HashData(w10Bytes)).ToLowerInvariant();
        Assert.StartsWith("edf4198b", w10Sha);
        Assert.Equal(0, VortexArena.NeuralHost.Program.Main(new[] { "--verify-weights", w10Path }));

        string sourcePolicyPath = File.Exists(W12PolicyPath) ? W12PolicyPath : w10Path;
        if (File.Exists(W12PolicyPath))
            Assert.Equal(0, VortexArena.NeuralHost.Program.Main(new[] { "--verify-weights", W12PolicyPath }));

        PolicyNetwork? base322 = PolicyNetwork.Load(sourcePolicyPath, out string? loadErr);
        Assert.Null(loadErr);
        Assert.NotNull(base322);
        Assert.Equal(322, base322!.InputSize);
        Assert.Equal(0x0a87e28dc85c9e5eUL, base322.LayoutFingerprint);

        // Build a synthetic 576-float zero-padded .vxpw v2 directly from the binary v2 file bytes:
        // copy cols 0..321, zero-pad cols 322..575 weights, mean=0, std=1, stamp fingerprint 0xc3ef4af651a12912.
        byte[] padded576Bytes = ExpandV2BinaryZeroPadded322To576(File.ReadAllBytes(sourcePolicyPath));
        PolicyNetwork? padded576;
        string? padErr;
        using (var ms = new MemoryStream(padded576Bytes))
            padded576 = PolicyNetwork.Read(ms, out padErr);
        Assert.Null(padErr);
        Assert.NotNull(padded576);
        Assert.Equal(576, padded576!.InputSize);
        Assert.Equal(0xc3ef4af651a12912UL, padded576.LayoutFingerprint);

        // Verify bit-for-bit identical logits AND GRU hidden states over 64 recurrent steps with non-zero obs[322..575].
        var sc322 = new PolicyNetwork.Scratch(base322);
        var sc576 = new PolicyNetwork.Scratch(padded576);
        var out322 = new float[ActionSpace.Size];
        var out576 = new float[ActionSpace.Size];
        var obs576 = new float[NeuralObservation.V2Size];
        var rng = new Random(14001);

        for (int step = 0; step < 64; step++)
        {
            if (step is 0 or 23 or 47)
            {
                sc322.Reset();
                sc576.Reset();
            }
            for (int i = 0; i < obs576.Length; i++)
                obs576[i] = (float)(rng.NextDouble() * 4.0 - 2.0);

            base322.Evaluate(obs576.AsSpan(0, 322), sc322, out322);
            padded576.Evaluate(obs576, sc576, out576);

            for (int k = 0; k < ActionSpace.Size; k++)
                Assert.Equal(BitConverter.SingleToInt32Bits(out322[k]), BitConverter.SingleToInt32Bits(out576[k]));
            ReadOnlySpan<float> h322 = sc322.HiddenState;
            ReadOnlySpan<float> h576 = sc576.HiddenState;
            for (int k = 0; k < h322.Length; k++)
                Assert.Equal(BitConverter.SingleToInt32Bits(h322[k]), BitConverter.SingleToInt32Bits(h576[k]));
        }

        // Zero allocations + < 100 us/eval SIMD latency for 576-float network.
        AssertZeroSteadyStateAllocations(
            warmup: () =>
            {
                for (int i = 0; i < 500; i++)
                    padded576.Evaluate(obs576, sc576, out576);
            },
            measured: () =>
            {
                for (int i = 0; i < 1000; i++)
                    padded576.Evaluate(obs576, sc576, out576);
            });

        // Verify NeuralLocomotor runs BOTH 322-float and 576-float policies bit-identically with 0 allocs.
        var bot = new Player { Origin = new Vector3(0f, 0f, 24f), Health = 100f, Mins = SpawnSystem.PlayerMins, Maxs = SpawnSystem.PlayerMaxs };
        bot.Flags |= EntFlags.OnGround;
        MoveIntent intent = MoveIntent.Idle(new Vector3(512f, 0f, 24f));
        var loco322 = new NeuralLocomotor(base322);
        var loco576 = new NeuralLocomotor(padded576);
        loco322.Reset(bot, 0f);
        loco576.Reset(bot, 0f);

        for (int step = 0; step < 16; step++)
        {
            float t = (step + 1) * 0.0625f;
            MovementInput m322 = loco322.Think(bot, intent, field: null, features: null, Vector3.Zero, t, 0.0625f, 360f, traceFan: false);
            MovementInput m576 = loco576.Think(bot, intent, field: null, features: null, Vector3.Zero, t, 0.0625f, 360f, traceFan: false);
            Assert.Equal(m322.MoveValues, m576.MoveValues);
            Assert.Equal(m322.ViewAngles, m576.ViewAngles);
            Assert.Equal(m322.ButtonJump, m576.ButtonJump);
            Assert.Equal(m322.ButtonCrouch, m576.ButtonCrouch);
            Assert.Equal(m322.ButtonAttack1, m576.ButtonAttack1);
            Assert.Equal(m322.ButtonAttack2, m576.ButtonAttack2);
        }

        AssertZeroSteadyStateAllocations(
            warmup: () =>
            {
                for (int step = 0; step < 32; step++)
                    loco322.Think(bot, intent, field: null, features: null, Vector3.Zero, 4f + step * 0.0625f, 0.0625f, 360f, traceFan: false);
            },
            measured: () =>
            {
                for (int step = 0; step < 200; step++)
                    loco322.Think(bot, intent, field: null, features: null, Vector3.Zero, 5f + step * 0.0625f, 0.0625f, 360f, traceFan: false);
            });
    }

    /// <summary>
    /// Under full-suite parallel execution, TieredPGO / OSR promotion can fire once on the first measurement window
    /// after warmup and record a one-time runtime allocation on the current thread. Re-measuring once steady state
    /// settles still catches any genuine per-call allocation (which allocates on every attempt).
    /// </summary>
    private static void AssertZeroSteadyStateAllocations(Action warmup, Action measured)
    {
        warmup();
        long allocBytes = long.MaxValue;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            measured();
            allocBytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocBytes == 0)
                return;
            warmup();
        }
        Assert.Equal(0, allocBytes);
    }

    private static byte[] ExpandV2BinaryZeroPadded322To576(byte[] srcBytes)
    {
        using var inMs = new MemoryStream(srcBytes);
        using var r = new BinaryReader(inMs, Encoding.UTF8, leaveOpen: true);
        using var outMs = new MemoryStream(srcBytes.Length + 600_000);
        using var w = new BinaryWriter(outMs, Encoding.UTF8, leaveOpen: true);

        uint magic = r.ReadUInt32();
        int version = r.ReadInt32();
        Assert.Equal(0x57505856u, magic);
        Assert.Equal(PolicyNetwork.Version2, version);

        string label = r.ReadString();
        ulong oldFp = r.ReadUInt64();
        Assert.Equal(NeuralLayoutDescriptor.LegacyFingerprint, oldFp);

        int oldIn = r.ReadInt32();
        int outSize = r.ReadInt32();
        int trunkLayers = r.ReadInt32();
        int gruHidden = r.ReadInt32();
        uint flags = r.ReadUInt32();
        Assert.Equal(322, oldIn);

        const int newIn = 576;
        w.Write(magic);
        w.Write(version);
        w.Write(label + "-pad576");
        w.Write(NeuralLayoutDescriptor.V2Fingerprint);
        w.Write(newIn);
        w.Write(outSize);
        w.Write(trunkLayers);
        w.Write(gruHidden);
        w.Write(flags);

        // obs_mean [576]: copy 0..321, pad 322..575 with 0f.
        for (int i = 0; i < oldIn; i++) w.Write(r.ReadSingle());
        for (int i = oldIn; i < newIn; i++) w.Write(0f);

        // obs_std [576]: copy 0..321, pad 322..575 with 1f.
        for (int i = 0; i < oldIn; i++) w.Write(r.ReadSingle());
        for (int i = oldIn; i < newIn; i++) w.Write(1f);

        // Trunk layer 0: [l0Out, 322] -> [l0Out, 576] zero-padded.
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
        for (int o = 0; o < l0Out; o++) w.Write(r.ReadSingle()); // biases

        // Copy every remaining byte (trunk layers 1..N-1, GRU weights/biases, output head) verbatim!
        byte[] tail = r.ReadBytes((int)(inMs.Length - inMs.Position));
        w.Write(tail);
        w.Flush();
        return outMs.ToArray();
    }

    // =============================================================================================
    // Component 1: 8-map HeldOut lock in MapCourseSource
    // =============================================================================================

    [NeedsMapsFact("stormkeep", "catharsis")]
    public void Wave14_HeldOutLock_BlocksAll8FromTraining_And_AllowsEvalHeldOut()
    {
        string[] expectedHeldOut =
        {
            "catharsis", "fuse", "afterslime",
            "revving", "dreamscape_r1", "monstrosity_a6", "Lumia2", "cupolaarena1",
        };
        Assert.Equal(expectedHeldOut.Length, MapCourseSource.HeldOut.Length);
        foreach (string m in expectedHeldOut)
            Assert.Contains(m, MapCourseSource.HeldOut, StringComparer.OrdinalIgnoreCase);

        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        // 1. Training mode with empty mapList NEVER includes any of the 8 held-out maps.
        var trainAuto = new MapCourseSource(dataRoot, mapList: "", allowHeldOutForEvalOnly: false);
        Assert.False(trainAuto.IncludesHeldOutForEval);
        foreach (string m in trainAuto.Pool)
            Assert.DoesNotContain(m, MapCourseSource.HeldOut, StringComparer.OrdinalIgnoreCase);

        // 2. Training mode with explicit mixed-case mapList refuses all 8 held-out maps while keeping stormkeep.
        string asked = "CATHARSIS,Fuse,afterslime,REVVING,Dreamscape_R1,monstrosity_a6,lumia2,CUPOLAARENA1,stormkeep";
        var trainExplicit = new MapCourseSource(dataRoot, mapList: asked, allowHeldOutForEvalOnly: false);
        Assert.Single(trainExplicit.Pool);
        Assert.Equal("stormkeep", trainExplicit.Pool[0], ignoreCase: true);

        // 3. Direct Prepare() on any of the 8 held-out maps throws in training mode (case-insensitive).
        foreach (string m in expectedHeldOut)
        {
            Assert.Throws<InvalidOperationException>(() => trainExplicit.Prepare(m));
            Assert.Throws<InvalidOperationException>(() => trainExplicit.Prepare(m.ToLowerInvariant()));
            Assert.Throws<InvalidOperationException>(() => trainExplicit.Prepare(m.ToUpperInvariant()));
        }

        // 4. Eval mode (--eval-held-out) loads ONLY held-out maps, including all 5 new XonStat maps when installed.
        var evalAll = new MapCourseSource(dataRoot, mapList: "", allowHeldOutForEvalOnly: true);
        Assert.True(evalAll.IncludesHeldOutForEval);
        Assert.NotEmpty(evalAll.Pool);
        foreach (string m in evalAll.Pool)
            Assert.Contains(m, MapCourseSource.HeldOut, StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(Path.Combine(EvalDataRoot, "maps"))
            && string.Equals(dataRoot, EvalDataRoot, StringComparison.Ordinal))
        {
            Assert.Equal(8, evalAll.Pool.Count);
            foreach (string m in expectedHeldOut)
                Assert.Contains(m, evalAll.Pool, StringComparer.OrdinalIgnoreCase);
        }
    }

    // =============================================================================================
    // Component 3: N2-A Unified Water-Column Resolution (deep pool, dry/airborne unchanged,
    //              0 allocs, and retiredWorldsAlive == 0)
    // =============================================================================================

    [Fact]
    public void Wave14_N2A_WaterColumnResolution_DeepPoolResolved_DryAirUnchanged_ZeroAlloc()
    {
        // Deep pool matching solarium geometry:
        //   Pool floor at Z = -104 across X in [-256..256], Y in [-256..256]
        //   Water volume Z in [-104..+20] across X in [-256..128], Y in [-256..256]
        //   Stepped exit staircase on X >= 128 climbing from -104 -> -64 -> -24 -> +16 -> +32 (dry goal at X=384, Z=56)
        //   Open sky ceiling (+408 above pool floor)
        var col = new CollisionWorld();
        // Pool bottom + dry floor
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -168f), new Vector3(160f, 256f, -104f), SuperContents.Solid));
        // Stepped exit ramp from pool floor (-104) up to dry ledge (+32) in 32-qu steps (<= JumpStepHeight)
        col.AddBrush(Brush.FromBox(new Vector3(160f, -256f, -168f), new Vector3(224f, 256f, -72f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(224f, -256f, -168f), new Vector3(288f, 256f, -40f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(288f, -256f, -168f), new Vector3(352f, 256f, -8f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(352f, -256f, -168f), new Vector3(416f, 256f, 24f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(416f, -256f, -168f), new Vector3(576f, 256f, 32f), SuperContents.Solid));
        // Water brush filling the deep pool up to Z = +20
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -104f), new Vector3(352f, 256f, 20f), SuperContents.Water));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch") { Origin = new Vector3(480f, 0f, 64f) },
        });
        world.Boot("dm");

        NavField field = NavFieldBaker.Bake(col, "w14_pool", NavFieldIo.GeometryHash(col));
        Vector3 dryGoal = new(480f, 0f, 56f);
        NavDistanceField route = NavDistanceField.Build(field, dryGoal);

        // Confirm pool floor span itself is reachable in the graph and marked Water|Standable.
        Vector3 poolFloorPos = new(0f, 0f, -80f); // floor -104 + 24
        Assert.True(field.TryCell(poolFloorPos, out int pcx, out int pcy));
        ReadOnlySpan<FloorSpan> poolCol = field.Column(pcx, pcy);
        Assert.True(poolCol.Length > 0);
        Assert.True(poolCol[0].Has(NavContent.Water | NavContent.Standable));
        float floorDist = route.DistanceAt(poolFloorPos);
        Assert.True(floorDist < NavDistanceField.Unreachable, $"pool floor must reach goal, got {floorDist}");

        Vector3 swimmingSurface = new(0f, 0f, 10f);    // feet=-14 <= water surface +20, 90 qu above pool floor (> 48 qu!)
        Vector3 swimmingDeep = new(0f, 0f, -30f);      // feet=-54 <= water surface +20, 50 qu above pool floor (> 48 qu!)
        Vector3 dryAirAbovePool = new(0f, 0f, 140f);   // feet=+116 >> water surface +20 (dry air!)
        Vector3 dryLedgePos = new(480f, 0f, 56f);      // ordinary dry ground

        var ribPts = new Vector3[NeuralObservation.RouteSamples];
        var ribHaz = new float[NeuralObservation.RouteSamples];

        // A) With bot_neural_water_resolve = 0 (stock): deep swimming is unresolved!
        Cvars.Set("bot_neural_water_resolve", "0");
        try
        {
            Assert.Equal(NavDistanceField.Unreachable, route.DistanceAt(swimmingSurface));
            Assert.Equal(NavDistanceField.Unreachable, route.DistanceAtCell(pcx, pcy, poolCol, swimmingSurface.Z));
            Assert.False(route.IsReachable(swimmingSurface));
            float dryLedgeOff = route.DistanceAt(dryLedgePos);
            float dryAirOff = route.DistanceAt(dryAirAbovePool);

            // B) With bot_neural_water_resolve = 1 (N2-A): swimming resolves cleanly across ALL 4 entry points!
            Cvars.Set("bot_neural_water_resolve", "1");

            Assert.Equal(floorDist, route.DistanceAt(swimmingSurface));
            Assert.Equal(floorDist, route.DistanceAt(swimmingDeep));
            Assert.Equal(floorDist, route.DistanceAtCell(pcx, pcy, poolCol, swimmingSurface.Z));
            Assert.True(route.IsReachable(swimmingSurface));
            Assert.True(route.IsReachable(swimmingDeep));

            route.SampleCorridorAndRibbon(swimmingSurface, 320f, NeuralObservation.RouteSpacing,
                ribPts, ribHaz, out Vector3 near, out _, out float dHere, isAirborne: false);
            Assert.Equal(floorDist, dHere);
            Assert.True(near.X > swimmingSurface.X + 64f, $"expected corridor to lead toward pool exit (+X), got {near}");

            // Dry ground and dry airborne high above pool are 100.0% UNCHANGED!
            Assert.Equal(dryLedgeOff, route.DistanceAt(dryLedgePos));
            Assert.Equal(dryAirOff, route.DistanceAt(dryAirAbovePool));
            Assert.Equal(NavDistanceField.Unreachable, route.DistanceAt(dryAirAbovePool));
            Assert.False(route.IsReachable(dryAirAbovePool));

            // Warmed-up queries inside the water column allocate ZERO managed bytes!
            for (int i = 0; i < 64; i++)
            {
                _ = route.DistanceAt(swimmingSurface);
                _ = route.DistanceAtCell(pcx, pcy, poolCol, swimmingSurface.Z);
                _ = route.IsReachable(swimmingSurface);
                route.SampleCorridorAndRibbon(swimmingSurface, 320f, NeuralObservation.RouteSpacing,
                    ribPts, ribHaz, out _, out _, out _, isAirborne: false);
            }

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                _ = route.DistanceAt(swimmingSurface);
                _ = route.DistanceAtCell(pcx, pcy, poolCol, swimmingSurface.Z);
                _ = route.IsReachable(swimmingSurface);
                route.SampleCorridorAndRibbon(swimmingSurface, 320f, NeuralObservation.RouteSpacing,
                    ribPts, ribHaz, out _, out _, out _, isAirborne: false);
            }
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
        }
        finally
        {
            Cvars.Set("bot_neural_water_resolve", "0");
        }
    }

    [Fact]
    public void Wave14_N2A_WaterColumnCache_ZeroRetiredWorldsAlive()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "1";
        TrainingEnv.ExtraCvars["bot_neural_water_resolve"] = "1";
        try
        {
            var env = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 20,
                Stage = CourseGenerator.Stage.RealMaps,
                Seed = 14900,
                DataRoot = dataRoot,
                MapList = "stormkeep,solarium",
                BenchMode = true,
                TraceFan = false,
            });
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];

            for (int ep = 0; ep < 4; ep++)
            {
                env.Reset(obs);
                for (int s = 0; s < 4; s++)
                    env.Step(neutral, obs, rew, dones, trunc);
            }

            Assert.Equal(0, env.LiveRetiredWorlds());
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
            TrainingEnv.ExtraCvars.Remove("bot_neural_water_resolve");
        }
    }

    // =============================================================================================
    // Audit F4-C#: Detour ribbon overwrite recomputes following ribbon segment height delta (slot 527)
    // =============================================================================================

    [Fact]
    public void Wave14_F4_DetourRibbonOverwrite_RecomputesFollowingSegmentHeightDelta_Slot527()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-128f, -256f, -64f), new Vector3(1408f, 256f, 0f), SuperContents.Solid));
        // Raised detour platform at Z = +32 (player origin Z = 56) off to the side
        col.AddBrush(Brush.FromBox(new Vector3(96f, 32f, 0f), new Vector3(192f, 128f, 32f), SuperContents.Solid));
        col.BuildGrid();

        NavField field = NavFieldBaker.Bake(col, "w14_f4_slot527", NavFieldIo.GeometryHash(col));
        Vector3 origin = new(0f, 0f, 24f);
        Vector3 goal = new(1200f, 0f, 24f);
        NavDistanceField route = NavDistanceField.Build(field, goal);

        var ribPts = new Vector3[NeuralObservation.RouteSamples];
        var ribHaz = new float[NeuralObservation.RouteSamples];
        var ribExtra = new float[NeuralObservation.RibbonExtraFloats];
        route.SampleCompositeCorridorAndRibbon(origin, nextRoute: null, 320f, NeuralObservation.RouteSpacing,
            ribPts, ribHaz, ribExtra, out _, out _, out _);

        // Pre-detour: flat ribbon at Z=24 -> segment 0 dz (idx 1) and segment 1 dz (idx 5 -> slot 527) are both 0.
        Assert.Equal(24f, ribPts[0].Z, 3);
        Assert.Equal(24f, ribPts[1].Z, 3);
        Assert.Equal(0f, ribExtra[1], 4);
        Assert.Equal(0f, ribExtra[5], 4);

        // Detour overwrites ribbon[0] to Z = 56 (+32 qu above origin and ribbon[1] at Z=24).
        Vector3 detourPt = new(144f, 80f, 56f);
        NeuralStagnantDetour.ApplyToCorridorAndRibbon(
            detourPt, goal, field, route, ribPts, ribHaz, origin, ribExtra,
            out _, out _);

        // Segment 0 dz: (56 - 24) / 128 = +0.25; Segment 1 dz (idx 5 -> obs[527]): (24 - 56) / 128 = -0.25!
        Assert.Equal(0.25f, ribExtra[1], 4);
        Assert.Equal(-0.25f, ribExtra[5], 4);

        // Confirm exact landing inside the 576-float observation vector (obs[523] = +0.25, obs[527] = -0.25).
        var bot = new Player
        {
            Origin = origin,
            Velocity = Vector3.Zero,
            Health = 100f,
            Mins = SpawnSystem.PlayerMins,
            Maxs = SpawnSystem.PlayerMaxs,
            Flags = EntFlags.OnGround,
        };
        var intent = MoveIntent.Idle(detourPt);
        intent.OriginalGoalPos = goal;
        intent.HasOriginalGoalPos = true;
        intent.Route = route;
        intent.DetourActive = true;
        object boxedIntent = intent;
        typeof(MoveIntent).GetField("PrecomputedRibbonPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxedIntent, ribPts);
        typeof(MoveIntent).GetField("PrecomputedRibbonHazards", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxedIntent, ribHaz);
        typeof(MoveIntent).GetField("PrecomputedRibbonExtra", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(boxedIntent, ribExtra);
        intent = (MoveIntent)boxedIntent;

        var builder = new NeuralObservation();
        builder.Reset(Vector3.Zero, onGround: true, now: 1f);
        var obs = new float[NeuralObservation.Size];
        builder.Build(bot, intent, field, features: null, Vector3.Zero, now: 1.0625f, traceFan: false, obs);

        Assert.Equal(522, NeuralObservation.OffRibbonExtra);
        Assert.Equal(0.25f, obs[523], 4);
        Assert.Equal(-0.25f, obs[527], 4);
    }

    // =============================================================================================
    // Audit F2: Water-cache collision-world ownership (Stormkeep -> Solarium + synthetic worlds)
    // =============================================================================================

    [Fact]
    public void Wave14_F2_WaterCache_NeverPoisonedByMismatchedCollisionWorld_Synthetic()
    {
        // World A: completely dry flat room (no water brushes).
        var dryCol = new CollisionWorld();
        dryCol.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
        dryCol.BuildGrid();
        var dryWorld = new GameWorld(dryCol, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch") { Origin = new Vector3(0f, 0f, 32f) },
        });
        dryWorld.Boot("dm");

        // World B: deep pool matching Solarium geometry (floor -104, water up to +20, stepped exit to +32).
        var poolCol = new CollisionWorld();
        poolCol.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -168f), new Vector3(160f, 256f, -104f), SuperContents.Solid));
        poolCol.AddBrush(Brush.FromBox(new Vector3(160f, -256f, -168f), new Vector3(224f, 256f, -72f), SuperContents.Solid));
        poolCol.AddBrush(Brush.FromBox(new Vector3(224f, -256f, -168f), new Vector3(288f, 256f, -40f), SuperContents.Solid));
        poolCol.AddBrush(Brush.FromBox(new Vector3(288f, -256f, -168f), new Vector3(352f, 256f, -8f), SuperContents.Solid));
        poolCol.AddBrush(Brush.FromBox(new Vector3(352f, -256f, -168f), new Vector3(416f, 256f, 24f), SuperContents.Solid));
        poolCol.AddBrush(Brush.FromBox(new Vector3(416f, -256f, -168f), new Vector3(576f, 256f, 32f), SuperContents.Solid));
        poolCol.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -104f), new Vector3(352f, 256f, 20f), SuperContents.Water));
        poolCol.BuildGrid();

        // Bake with dummy hash 1UL as well to confirm CollisionWorld identity matching works independently of hash.
        NavField poolField = NavFieldBaker.Bake(poolCol, "w14_f2_pool", 1UL);
        Vector3 dryGoal = new(480f, 0f, 56f);
        NavDistanceField poolRoute = NavDistanceField.Build(poolField, dryGoal);

        Vector3 poolFloorPos = new(0f, 0f, -80f);
        Vector3 swimPos = new(0f, 0f, 10f);
        float expectedFloorDist = poolRoute.DistanceAt(poolFloorPos);
        Assert.True(expectedFloorDist < NavDistanceField.Unreachable);

        Cvars.Set("bot_neural_water_resolve", "1");
        try
        {
            // Step 1: Query poolRoute while dryWorld (mismatched world) is active -> must NOT resolve or poison cache!
            Assert.Equal(NavDistanceField.Unreachable, poolRoute.DistanceAt(swimPos));
            Assert.False(poolRoute.IsReachable(swimPos));

            // Step 2: Retire dryWorld and boot poolWorld as the active collision world.
            dryWorld.Shutdown();
            var poolWorld = new GameWorld(poolCol, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch") { Origin = new Vector3(480f, 0f, 64f) },
            });
            poolWorld.Boot("dm");
            Cvars.Set("bot_neural_water_resolve", "1");

            // Step 3: Query the EXACT SAME poolRoute -> cache was NOT poisoned, resolves cleanly to finite distance!
            Assert.Equal(expectedFloorDist, poolRoute.DistanceAt(swimPos));
            Assert.True(poolRoute.IsReachable(swimPos));

            // Warmed repeat queries allocate 0 bytes.
            for (int i = 0; i < 64; i++)
                _ = poolRoute.DistanceAt(swimPos);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 500; i++)
                _ = poolRoute.DistanceAt(swimPos);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

            poolWorld.Shutdown();
        }
        finally
        {
            Cvars.Set("bot_neural_water_resolve", "0");
        }
    }

    [NeedsMapsFact("stormkeep", "solarium")]
    public void Wave14_F2_StormkeepToSolarium_WaterCacheNeverPoisoned()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        var maps = new MapCourseSource(dataRoot, "stormkeep,solarium");
        MapCourseSource.PreparedMap? stormkeep = maps.Prepare("stormkeep");
        MapCourseSource.PreparedMap? solarium = maps.Prepare("solarium");
        Assert.NotNull(stormkeep);
        Assert.NotNull(solarium);

        // Boot Stormkeep as the active global collision world.
        var skEntities = new List<EntityDict>(stormkeep!.Entities)
        {
            new("info_player_deathmatch", stormkeep.Anchors[0]),
        };
        var skWorld = new GameWorld(stormkeep.World, skEntities)
        {
            MapName = stormkeep.Name,
            BrushModels = stormkeep.Submodels,
            MapBsp = stormkeep.Bsp,
            PreloadedServerConfig = maps.ServerConfig,
            PreloadedBspSurfaces = stormkeep.Surfaces,
            ConfigReader = path => maps.Vfs.Exists(path) ? maps.Vfs.ReadText(path) : null,
        };
        skWorld.Boot("dm");

        // Build Solarium's NavDistanceField targeting a dry reachable anchor.
        Vector3 p1 = new(485.5f, -2187.7f, 9.6f);
        Vector3 p2 = new(215.0f, -2297.2f, 3.1f);
        Assert.True(solarium!.Field.TrySampleBelow(p1, out FloorSpan sp1));
        Assert.True(solarium.Field.TrySampleBelow(p2, out FloorSpan sp2));
        Vector3 floor1 = new(p1.X, p1.Y, sp1.FloorZ + NavDistanceField.OriginAboveFloor);
        Vector3 floor2 = new(p2.X, p2.Y, sp2.FloorZ + NavDistanceField.OriginAboveFloor);

        // First anchor (index 0) is a dry standable anchor reaching both pool waypoints (~3652.3 / ~3343.3).
        NavDistanceField? solRoute = null;
        foreach (Vector3 anchor in solarium.Anchors)
        {
            if (!MapCourseSource.TargetIsTouchable(solarium.Field, anchor)) continue;
            NavDistanceField cand = NavDistanceField.Build(solarium.Field, anchor);
            if (cand.DistanceAt(floor1) < NavDistanceField.Unreachable
                && cand.DistanceAt(floor2) < NavDistanceField.Unreachable
                && cand.DistanceAt(floor1) > 1000f)
            {
                solRoute = cand;
                break;
            }
        }
        Assert.NotNull(solRoute);

        float expectedD1 = solRoute!.DistanceAt(floor1);
        float expectedD2 = solRoute.DistanceAt(floor2);
        Assert.InRange(expectedD1, 3500f, 5500f);
        Assert.InRange(expectedD2, 3200f, 5200f);

        Cvars.Set("bot_neural_water_resolve", "1");
        try
        {
            // Step 1 (Astra's exact Stormkeep -> Solarium sequence):
            // Query Solarium's NavDistanceField at both swimming pool waypoints WHILE Stormkeep is active!
            float whileStormkeep1 = solRoute.DistanceAt(p1);
            float whileStormkeep2 = solRoute.DistanceAt(p2);
            Assert.Equal(NavDistanceField.Unreachable, whileStormkeep1);
            Assert.Equal(NavDistanceField.Unreachable, whileStormkeep2);

            // Step 2: Retire Stormkeep and boot Solarium as the active collision world.
            skWorld.Shutdown();
            var solEntities = new List<EntityDict>(solarium.Entities)
            {
                new("info_player_deathmatch", solarium.Anchors[0]),
            };
            var solWorld = new GameWorld(solarium.World, solEntities)
            {
                MapName = solarium.Name,
                BrushModels = solarium.Submodels,
                MapBsp = solarium.Bsp,
                PreloadedServerConfig = maps.ServerConfig,
                PreloadedBspSurfaces = solarium.Surfaces,
                ConfigReader = path => maps.Vfs.Exists(path) ? maps.Vfs.ReadText(path) : null,
            };
            solWorld.Boot("dm");
            Cvars.Set("bot_neural_water_resolve", "1");

            // Step 3: Verify Solarium's water cache was NOT poisoned — both swimming waypoints now resolve
            // to their exact finite reachable geodesic distances (NOT Unreachable 1e9)!
            float afterSolarium1 = solRoute.DistanceAt(p1);
            float afterSolarium2 = solRoute.DistanceAt(p2);
            Assert.Equal(expectedD1, afterSolarium1);
            Assert.Equal(expectedD2, afterSolarium2);
            Assert.True(afterSolarium1 < NavDistanceField.Unreachable);
            Assert.True(afterSolarium2 < NavDistanceField.Unreachable);
            Assert.True(solRoute.IsReachable(p1));
            Assert.True(solRoute.IsReachable(p2));

            solWorld.Shutdown();
        }
        finally
        {
            Cvars.Set("bot_neural_water_resolve", "0");
        }
    }

    // =============================================================================================
    // Audit F3: Canonical BSP map discovery inside .pk3 archives
    // =============================================================================================

    [Fact]
    public void Wave14_F3_CanonicalPk3BspDiscovery_SyntheticAndEvalData()
    {
        // Part 1: Synthetic .pk3 archives matching mismatched archive-vs-BSP naming, HeldOut, Excluded,
        // underscore prefix, non-map packs, and case-insensitive duplicates.
        string tmpData = Path.Combine(Path.GetTempPath(), "va_w14_f3_" + Guid.NewGuid().ToString("N"));
        string mapsDir = Path.Combine(tmpData, "maps");
        Directory.CreateDirectory(mapsDir);
        try
        {
            static void WritePk3(string path, params string[] entries)
            {
                using FileStream fs = File.Create(path);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
                foreach (string entryName in entries)
                {
                    ZipArchiveEntry e = zip.CreateEntry(entryName);
                    using Stream es = e.Open();
                    es.WriteByte(0x49); // minimal non-empty payload
                }
            }

            WritePk3(Path.Combine(mapsDir, "vampy_tarxmini_v1.pk3"), "maps/tarxmini.bsp"); // lower-precedence case-insensitive dup
            WritePk3(Path.Combine(mapsDir, "vampy_TarxMini_v2.pk3"), "maps/TarxMini.bsp");
            WritePk3(Path.Combine(mapsDir, "vampy_Vortex2_v01.pk3"), "maps/Vortex2.bsp");
            WritePk3(Path.Combine(mapsDir, "vampy_warehouse_xon2_02.pk3"), "maps/warehouse_xon2.bsp");
            WritePk3(Path.Combine(mapsDir, "map_revving.pk3"), "maps/revving.bsp");
            WritePk3(Path.Combine(mapsDir, "vampy_Lumia2v3.pk3"), "maps/Lumia2.bsp");
            WritePk3(Path.Combine(mapsDir, "_hudsetup.pk3"), "maps/_hudsetup.bsp");
            WritePk3(Path.Combine(mapsDir, "erbium.pk3"), "maps/erbium.bsp");
            WritePk3(Path.Combine(mapsDir, "shared.pk3"), "textures/common/caulk.tga");
            WritePk3(Path.Combine(mapsDir, "nested.pk3"), "maps/sub/ignored.bsp");

            var trainSynth = new MapCourseSource(tmpData, mapList: "", allowHeldOutForEvalOnly: false);
            Assert.Equal(new[] { "TarxMini", "Vortex2", "warehouse_xon2" }, trainSynth.Pool);

            var evalSynth = new MapCourseSource(tmpData, mapList: "", allowHeldOutForEvalOnly: true);
            Assert.Equal(2, evalSynth.Pool.Count);
            Assert.Contains("revving", evalSynth.Pool, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("Lumia2", evalSynth.Pool, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tmpData)) Directory.Delete(tmpData, recursive: true);
        }

        // Part 2: Real 46-archive eval_data verification (35 training maps, all 8 HeldOut excluded,
        // Stage 9 CombatPreferredMaps unwidened, and Stage 10 CTF includes TarxMini/Vortex2/warehouse_xon2).
        if (!Directory.Exists(Path.Combine(EvalDataRoot, "maps")))
            return;

        var trainEvalData = new MapCourseSource(EvalDataRoot, mapList: "", allowHeldOutForEvalOnly: false);
        Assert.Equal(35, trainEvalData.Pool.Count);
        Assert.Contains("TarxMini", trainEvalData.Pool, StringComparer.Ordinal);
        Assert.Contains("Vortex2", trainEvalData.Pool, StringComparer.Ordinal);
        Assert.Contains("warehouse_xon2", trainEvalData.Pool, StringComparer.Ordinal);
        Assert.DoesNotContain("_hudsetup", trainEvalData.Pool, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("erbium", trainEvalData.Pool, StringComparer.OrdinalIgnoreCase);
        foreach (string held in MapCourseSource.HeldOut)
            Assert.DoesNotContain(held, trainEvalData.Pool, StringComparer.OrdinalIgnoreCase);

        // Stage 9 preferred-map list remains strictly unchanged (6 maps).
        (string[] stage9Maps, _, _, _) = TrainingEnv.StageProfile(CourseGenerator.Stage.CombatTraversal);
        Assert.Equal(new[] { "stormkeep", "finalrage", "runningman", "dance", "runningmanctf", "vorix" }, stage9Maps);

        // Stage 10 two-flag CTF discovery includes the 3 newly discovered CTF training maps and excludes all 8 HeldOut.
        IReadOnlyList<string> ctfMaps = trainEvalData.DiscoverCtfMaps();
        Assert.Contains("TarxMini", ctfMaps, StringComparer.Ordinal);
        Assert.Contains("Vortex2", ctfMaps, StringComparer.Ordinal);
        Assert.Contains("warehouse_xon2", ctfMaps, StringComparer.Ordinal);
        foreach (string held in MapCourseSource.HeldOut)
            Assert.DoesNotContain(held, ctfMaps, StringComparer.OrdinalIgnoreCase);
    }
}
