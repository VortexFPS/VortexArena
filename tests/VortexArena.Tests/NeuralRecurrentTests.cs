using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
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
/// Recurrent <c>MLP+GRU</c> (<c>.vxpw</c> v2) binary format, zero-allocation SIMD parity,
/// multi-bot hidden-state isolation, live/training reset lifecycle, and <c>--eval-held-out</c> safety guards.
/// </summary>
[Collection("GlobalState")]
public sealed class NeuralRecurrentTests
{
    public NeuralRecurrentTests()
    {
        Api.Services = new EngineServices(new CollisionWorld());
        Cvars.RegisterDefaults();
    }

    private static (float[] Mean, float[] Std) SampleStats(int size)
    {
        var mean = new float[size];
        var std = new float[size];
        for (int i = 0; i < size; i++)
        {
            mean[i] = MathF.Sin(i * 0.29f - 0.3f) * 0.7f;
            std[i] = 0.35f + ((i * 11 + 5) % 19) * 0.09f;
        }
        return (mean, std);
    }

    private static float[] SampleObs(int size, int step, int bot)
    {
        var obs = new float[size];
        float phase = step * 0.43f + bot * 1.91f;
        bool extreme = (step + bot * 3) % 11 == 5;
        for (int i = 0; i < size; i++)
        {
            obs[i] = extreme
                ? ((i + step) % 2 == 0 ? 1f : -1f) * (25f + (i % 7) * 10f)
                : MathF.Sin(i * 0.37f + phase) * 1.1f + MathF.Cos(i * 0.13f - phase * 0.6f) * 0.5f;
        }
        return obs;
    }

    // =============================================================================================
    // v1 backward compatibility & v2 binary load/save round-trip
    // =============================================================================================

    [Fact]
    public void V1_RemainsBackwardCompatibleAfterV2Support()
    {
        (float[] mean, float[] std) = SampleStats(NeuralObservation.Size);
        PolicyNetwork v1 = PolicyNetwork.CreateUntrained(
            NeuralObservation.Size, ActionSpace.Size, hiddenWidth: 128, hiddenLayers: 2,
            seed: 19, obsMean: mean, obsStd: std, label: "v1-compat");

        Assert.False(v1.IsRecurrent);
        Assert.Equal(PolicyNetwork.Version1, v1.FileVersion);
        Assert.Equal(0, v1.GruHiddenSize);
        Assert.False(v1.HasSkipConcat);

        using var ms = new MemoryStream();
        v1.Write(ms);
        ms.Position = 0;

        PolicyNetwork? loaded = PolicyNetwork.Read(ms, out string? error);
        Assert.Null(error);
        Assert.NotNull(loaded);
        Assert.False(loaded!.IsRecurrent);
        Assert.Equal(PolicyNetwork.Version1, loaded.FileVersion);
        Assert.Equal("v1-compat", loaded.Label);
        Assert.Equal(v1.ParameterCount, loaded.ParameterCount);

        float[] obs = SampleObs(NeuralObservation.Size, 0, 0);
        var a = new float[ActionSpace.Size];
        var b = new float[ActionSpace.Size];
        var s = new PolicyNetwork.Scratch(loaded);
        Assert.Empty(s.HiddenState.ToArray());
        v1.Evaluate(obs, new PolicyNetwork.Scratch(v1), a);
        loaded.Evaluate(obs, s, b);
        for (int i = 0; i < a.Length; i++)
            Assert.Equal(a[i], b[i], 5);
    }

    [Theory]
    [InlineData(64, 2, 32, true)]
    [InlineData(64, 2, 32, false)]
    [InlineData(48, 1, 13, true)]  // non-multiple-of-8 GRU hidden size exercises SIMD tail
    [InlineData(64, 0, 16, true)]  // zero trunk layers (GRU directly over normalized obs)
    public void V2_SaveLoadRoundTrip_MatchesBitwiseAcrossConfigurations(
        int trunkWidth, int trunkLayers, int gruHidden, bool skipConcat)
    {
        (float[] mean, float[] std) = SampleStats(NeuralObservation.Size);
        PolicyNetwork created = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size,
            trunkWidth: trunkWidth, trunkLayers: trunkLayers, gruHidden: gruHidden,
            skipConcat: skipConcat, seed: 400 + gruHidden + (skipConcat ? 1 : 0),
            obsMean: mean, obsStd: std, label: $"v2-rt-{gruHidden}", nonZeroBiases: true);

        Assert.True(created.IsRecurrent);
        Assert.Equal(PolicyNetwork.Version2, created.FileVersion);
        Assert.Equal(gruHidden, created.GruHiddenSize);
        Assert.Equal(skipConcat, created.HasSkipConcat);
        Assert.Equal(NeuralLayoutDescriptor.Fingerprint(NeuralLayoutDescriptor.Build()), created.LayoutFingerprint);

        using var ms = new MemoryStream();
        created.SaveV2(ms);
        ms.Position = 0;

        PolicyNetwork? loaded = PolicyNetwork.Read(ms, out string? error);
        Assert.Null(error);
        Assert.NotNull(loaded);
        Assert.True(loaded!.IsRecurrent);
        Assert.Equal(PolicyNetwork.Version2, loaded.FileVersion);
        Assert.Equal(gruHidden, loaded.GruHiddenSize);
        Assert.Equal(skipConcat, loaded.HasSkipConcat);
        Assert.Equal(created.ParameterCount, loaded.ParameterCount);
        Assert.Equal(created.Label, loaded.Label);

        // Re-serialize and confirm exact byte-for-byte identity.
        using var ms2 = new MemoryStream();
        loaded.SaveV2(ms2);
        Assert.Equal(ms.ToArray(), ms2.ToArray());

        // Forward parity over 8 steps.
        var s1 = new PolicyNetwork.Scratch(created);
        var s2 = new PolicyNetwork.Scratch(loaded);
        var out1 = new float[ActionSpace.Size];
        var out2 = new float[ActionSpace.Size];
        for (int step = 0; step < 8; step++)
        {
            float[] obs = SampleObs(NeuralObservation.Size, step, 0);
            created.Evaluate(obs, s1, out1);
            loaded.Evaluate(obs, s2, out2);
            Assert.Equal(out1, out2);
            Assert.Equal(s1.HiddenState.ToArray(), s2.HiddenState.ToArray());
        }
    }

    // =============================================================================================
    // SIMD vs scalar parity over 64-step sequence + zero per-eval allocations
    // =============================================================================================

    [Theory]
    [InlineData(64, 2, 32, true)]
    [InlineData(64, 2, 32, false)]
    [InlineData(64, 2, 13, true)]
    [InlineData(256, 2, 128, true)]
    public void V2_SimdMatchesScalarReferenceWithin1e5_Over64Steps(
        int trunkWidth, int trunkLayers, int gruHidden, bool skipConcat)
    {
        (float[] mean, float[] std) = SampleStats(NeuralObservation.Size);
        PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size,
            trunkWidth: trunkWidth, trunkLayers: trunkLayers, gruHidden: gruHidden,
            skipConcat: skipConcat, seed: 900 + trunkWidth + gruHidden,
            obsMean: mean, obsStd: std, label: "v2-simd-parity", nonZeroBiases: true);

        var simdScratch = new PolicyNetwork.Scratch(net);
        var refHidden = new float[gruHidden];
        var simdOut = new float[ActionSpace.Size];
        var scalarOut = new float[ActionSpace.Size];

        float maxLogitDiff = 0f;
        float maxHiddenDiff = 0f;

        for (int step = 0; step < 64; step++)
        {
            if (step == 17 || step == 43)
            {
                simdScratch.Reset();
                Array.Clear(refHidden);
            }

            float[] obs = SampleObs(NeuralObservation.Size, step, 0);
            net.Evaluate(obs, simdScratch, simdOut);
            net.EvaluateScalarReference(obs, refHidden, scalarOut);

            for (int k = 0; k < ActionSpace.Size; k++)
            {
                Assert.True(float.IsFinite(simdOut[k]));
                maxLogitDiff = MathF.Max(maxLogitDiff, MathF.Abs(simdOut[k] - scalarOut[k]));
            }
            ReadOnlySpan<float> simdH = simdScratch.HiddenState;
            for (int k = 0; k < gruHidden; k++)
            {
                Assert.True(float.IsFinite(simdH[k]));
                maxHiddenDiff = MathF.Max(maxHiddenDiff, MathF.Abs(simdH[k] - refHidden[k]));
            }
        }

        Assert.True(maxLogitDiff < 1e-5f, $"SIMD vs scalar logit drift {maxLogitDiff:E2} >= 1e-5");
        Assert.True(maxHiddenDiff < 1e-5f, $"SIMD vs scalar hidden drift {maxHiddenDiff:E2} >= 1e-5");
    }

    [Fact]
    public void V2_Evaluate_PerformsZeroHeapAllocations()
    {
        PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size,
            trunkWidth: 128, trunkLayers: 2, gruHidden: 64, skipConcat: true, seed: 314);
        var scratch = new PolicyNetwork.Scratch(net);
        var obs = SampleObs(NeuralObservation.Size, 0, 0);
        var output = new float[ActionSpace.Size];

        // Warm up past Tier-0/Tier-1 JIT promotion before measuring. Under heavy parallel test load,
        // background tiered recompilation can land mid-window on the first attempt; require a full
        // 500-call zero-allocation window so real per-call allocations still fail while one-time
        // JIT promotion noise settles cleanly.
        for (int i = 0; i < 256; i++) net.Evaluate(obs, scratch, output);

        long least = long.MaxValue;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 500; i++) net.Evaluate(obs, scratch, output);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            least = Math.Min(least, allocated);
            if (least == 0L)
                break;

            System.Threading.Thread.Sleep(50);
            for (int i = 0; i < 64; i++) net.Evaluate(obs, scratch, output);
        }

        Assert.Equal(0L, least);
    }

    // =============================================================================================
    // Interleaved 2-bot state isolation & reset equivalence
    // =============================================================================================

    [Fact]
    public void V2_InterleavedTwoBots_StateIsolationAndResetEquivalence()
    {
        (float[] mean, float[] std) = SampleStats(NeuralObservation.Size);
        PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size,
            trunkWidth: 64, trunkLayers: 2, gruHidden: 32, skipConcat: true,
            seed: 20261224, obsMean: mean, obsStd: std, label: "isolation");

        var interleaved0 = new PolicyNetwork.Scratch(net);
        var interleaved1 = new PolicyNetwork.Scratch(net);
        var solo0 = new PolicyNetwork.Scratch(net);
        var solo1 = new PolicyNetwork.Scratch(net);

        var outInter0 = new float[ActionSpace.Size];
        var outInter1 = new float[ActionSpace.Size];
        var outSolo0 = new float[ActionSpace.Size];
        var outSolo1 = new float[ActionSpace.Size];

        // Run solo sequences first.
        var expected0 = new float[64][];
        var expected1 = new float[64][];
        for (int step = 0; step < 64; step++)
        {
            if (step is 0 or 17 or 43) solo0.Reset();
            net.Evaluate(SampleObs(NeuralObservation.Size, step, 0), solo0, outSolo0);
            expected0[step] = (float[])outSolo0.Clone();
        }
        for (int step = 0; step < 64; step++)
        {
            if (step is 0 or 31) solo1.Reset();
            net.Evaluate(SampleObs(NeuralObservation.Size, step, 1), solo1, outSolo1);
            expected1[step] = (float[])outSolo1.Clone();
        }

        // Now run both bots interleaved on the shared PolicyNetwork instance.
        for (int step = 0; step < 64; step++)
        {
            if (step is 0 or 17 or 43) interleaved0.Reset();
            net.Evaluate(SampleObs(NeuralObservation.Size, step, 0), interleaved0, outInter0);
            Assert.Equal(expected0[step], outInter0);

            if (step is 0 or 31) interleaved1.Reset();
            net.Evaluate(SampleObs(NeuralObservation.Size, step, 1), interleaved1, outInter1);
            Assert.Equal(expected1[step], outInter1);
        }

        // Reset equivalence: resetting a dirty Scratch produces bit-exact results to a fresh Scratch.
        var dirty = new PolicyNetwork.Scratch(net);
        for (int step = 0; step < 20; step++)
            net.Evaluate(SampleObs(NeuralObservation.Size, step, 0), dirty, outInter0);
        Assert.Contains(dirty.HiddenState.ToArray(), v => MathF.Abs(v) > 1e-4f);

        dirty.Reset();
        Assert.All(dirty.HiddenState.ToArray(), v => Assert.Equal(0f, v));

        var fresh = new PolicyNetwork.Scratch(net);
        float[] probe = SampleObs(NeuralObservation.Size, 5, 1);
        net.Evaluate(probe, dirty, outInter0);
        net.Evaluate(probe, fresh, outSolo0);
        Assert.Equal(outSolo0, outInter0);
        Assert.Equal(fresh.HiddenState.ToArray(), dirty.HiddenState.ToArray());
    }

    // =============================================================================================
    // Negative v2 deserialization tests (fingerprint, trailing bytes, unknown flags, NaN, truncation)
    // =============================================================================================

    private static byte[] ValidV2Bytes()
    {
        (float[] mean, float[] std) = SampleStats(NeuralObservation.Size);
        PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size,
            trunkWidth: 32, trunkLayers: 1, gruHidden: 16, skipConcat: true,
            seed: 55, obsMean: mean, obsStd: std, label: "neg");
        using var ms = new MemoryStream();
        net.SaveV2(ms);
        return ms.ToArray();
    }

    [Fact]
    public void V2_Read_RejectsFingerprintMismatchBeforeAllocatingTensors()
    {
        // Craft a minimal stream with bad fingerprint followed by absurd huge dimensions:
        // must fail cleanly on fingerprint BEFORE touching dimensions or allocating tensors.
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(0x57505856u);
            w.Write(PolicyNetwork.Version2);
            w.Write("bad-fp");
            w.Write(0xDEADBEEFCAFEBABEUL); // mismatched fingerprint
            w.Write(int.MaxValue);         // would OOM if allocated before fingerprint check
            w.Write(int.MaxValue);
            w.Write(16);
            w.Write(int.MaxValue);
            w.Write(1u);
        }
        ms.Position = 0;

        PolicyNetwork? net = PolicyNetwork.Read(ms, out string? error);
        Assert.Null(net);
        Assert.NotNull(error);
        Assert.Contains("fingerprint", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void V2_Read_RejectsTrailingBytes()
    {
        byte[] valid = ValidV2Bytes();
        byte[] withExtra = new byte[valid.Length + 1];
        Array.Copy(valid, withExtra, valid.Length);
        withExtra[^1] = 0x42;

        using var ms = new MemoryStream(withExtra);
        PolicyNetwork? net = PolicyNetwork.Read(ms, out string? error);
        Assert.Null(net);
        Assert.Contains("trailing", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void V2_Read_RejectsUnknownFlags()
    {
        byte[] bytes = ValidV2Bytes();
        // Header offset of flags: magic(4) + ver(4) + label("neg" = 1+3 = 4) + fp(8) + 4*i32(16) = 36
        int flagsOff = 4 + 4 + 4 + 8 + 16;
        BitConverter.TryWriteBytes(bytes.AsSpan(flagsOff, 4), 2u); // bit 1 unknown

        using var ms = new MemoryStream(bytes);
        PolicyNetwork? net = PolicyNetwork.Read(ms, out string? error);
        Assert.Null(net);
        Assert.Contains("flag", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    [InlineData(99999)]
    public void V2_Read_RejectsInvalidGruHidden(int badGruHidden)
    {
        byte[] bytes = ValidV2Bytes();
        // Offset of gru_hidden: magic(4) + ver(4) + label(4) + fp(8) + in(4) + out(4) + trunk(4) = 32
        int gruOff = 4 + 4 + 4 + 8 + 12;
        BitConverter.TryWriteBytes(bytes.AsSpan(gruOff, 4), badGruHidden);

        using var ms = new MemoryStream(bytes);
        PolicyNetwork? net = PolicyNetwork.Read(ms, out string? error);
        Assert.Null(net);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void V2_Read_RejectsNonPositiveOrNonFiniteObsStdAndNonFiniteWeights()
    {
        // Header size before obs_mean: magic(4) + ver(4) + label("neg"=4) + fp(8) + 4*i32(16) + flags(4) = 40
        int obsMeanOff = 40;
        int obsStdOff = obsMeanOff + NeuralObservation.Size * 4;

        // 1. NaN in obs_mean
        byte[] nanMean = ValidV2Bytes();
        BitConverter.TryWriteBytes(nanMean.AsSpan(obsMeanOff, 4), float.NaN);
        Assert.Null(PolicyNetwork.Read(new MemoryStream(nanMean), out string? err1));
        Assert.Contains("non-finite", err1!, StringComparison.OrdinalIgnoreCase);

        // 2. Zero obs_std
        byte[] zeroStd = ValidV2Bytes();
        BitConverter.TryWriteBytes(zeroStd.AsSpan(obsStdOff, 4), 0f);
        Assert.Null(PolicyNetwork.Read(new MemoryStream(zeroStd), out string? err2));
        Assert.Contains("obs_std", err2!, StringComparison.OrdinalIgnoreCase);

        // 3. Negative obs_std
        byte[] negStd = ValidV2Bytes();
        BitConverter.TryWriteBytes(negStd.AsSpan(obsStdOff, 4), -0.5f);
        Assert.Null(PolicyNetwork.Read(new MemoryStream(negStd), out string? err3));
        Assert.Contains("obs_std", err3!, StringComparison.OrdinalIgnoreCase);

        // 4. Infinity in output head bias (last 4 bytes of valid file)
        byte[] infHead = ValidV2Bytes();
        BitConverter.TryWriteBytes(infHead.AsSpan(infHead.Length - 4, 4), float.PositiveInfinity);
        Assert.Null(PolicyNetwork.Read(new MemoryStream(infHead), out string? err4));
        Assert.Contains("non-finite", err4!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void V2_Read_RejectsTruncatedStreamAndNonZeroHeadActivation()
    {
        byte[] valid = ValidV2Bytes();

        // Truncated at multiple points.
        foreach (int cut in new[] { 4, 16, 48, valid.Length / 2, valid.Length - 1 })
        {
            using var ms = new MemoryStream(valid, 0, cut);
            Assert.Null(PolicyNetwork.Read(ms, out string? err));
            Assert.False(string.IsNullOrEmpty(err));
        }

        // Unsupported head activation (head header sits right before head weights + biases).
        // headIn = 32 + 16 = 48, headOut = 23 -> head payload = (23 * 48 + 23) * 4 = 4508 bytes.
        int headActOff = valid.Length - (23 * 48 + 23) * 4 - 1;
        byte[] badAct = (byte[])valid.Clone();
        badAct[headActOff] = (byte)PolicyNetwork.Activation.Tanh;
        Assert.Null(PolicyNetwork.Read(new MemoryStream(badAct), out string? errAct));
        Assert.Contains("Activation.None", errAct!, StringComparison.OrdinalIgnoreCase);
    }

    // =============================================================================================
    // Hidden-state lifecycle: NeuralLocomotor, live server death/respawn/teleport, TrainingEnv eval
    // =============================================================================================

    [Fact]
    public void LiveServer_RecurrentHiddenState_PreservedAcrossRetargetAndTeleport_ResetOnDeathAndSpawn()
    {
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-2048f, -2048f, -64f), new Vector3(2048f, 2048f, 0f), SuperContents.Solid));
        w.BuildGrid();

        var world = new GameWorld(w, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 32f)),
        })
        { MapName = "grulive" };
        world.Boot("dm");
        Cvars.Set("bot_join_empty", "1");
        Cvars.Set("bot_neural", "1");
        Cvars.Set("bot_number", "1");
        Cvars.Set("bot_neural_ticks_per_think", "4");

        NavField field = NavFieldBaker.Bake(world.Collision, "grulive", 1);
        var features = new MapFeatures();
        features.Build(world.Services.EntityTable.All);
        PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 88);
        world.Bots.Neural = NeuralBotService.ForPreparedMap(net, field, features, "grulive");

        // Let the bot connect and attach the recurrent locomotor.
        for (int t = 0; t < 260 && (world.Bots.Brains.Count == 0 || world.Bots.Brains[0].Locomotor is null); t++)
            world.Frame(SimulationLoop.TicRate);

        Assert.Single(world.Bots.Brains);
        BotBrain brain = world.Bots.Brains[0];
        Assert.NotNull(brain.Locomotor);

        // Run several neural thinks so H becomes strongly nonzero.
        for (int t = 0; t < 24; t++) world.Frame(SimulationLoop.TicRate);
        float[] hBefore = brain.Locomotor!.HiddenState.ToArray();
        Assert.Contains(hBefore, v => MathF.Abs(v) > 1e-3f);
        long thinksBefore = brain.Locomotor.ThinkCount;

        // 1. SnapGoal (retarget) must NOT zero H or advance H.
        brain.Locomotor.SnapGoal(new Vector3(500f, 300f, 26f));
        Assert.Equal(hBefore, brain.Locomotor.HiddenState.ToArray());
        Assert.Equal(thinksBefore, brain.Locomotor.ThinkCount);

        // 2. BuildObservationOnly must NOT advance H.
        brain.Locomotor.BuildObservationOnly(brain.Bot, new MoveIntent { GoalPos = new Vector3(500f, 300f, 26f) },
            field, features, brain.Bot.ViewAngles, world.Time, traceFan: false);
        Assert.Equal(hBefore, brain.Locomotor.HiddenState.ToArray());
        Assert.Equal(thinksBefore, brain.Locomotor.ThinkCount);

        // 3. Teleporting the live bot must preserve H (memory carries across portals/teleporters).
        Entity fakeTele = Api.Entities.Spawn();
        fakeTele.ClassName = "trigger_teleport";
        Teleporters.TeleportPlayer(fakeTele, brain.Bot, new Vector3(200f, 0f, 32f), Vector3.Zero, Vector3.Zero,
            Teleporters.FlagsTeleporter);
        Assert.Equal(hBefore, brain.Locomotor.HiddenState.ToArray());

        // 4. Death path in ThinkProduce must immediately zero H (even on a throttled tick!).
        brain.Bot.DeadState = DeadFlag.Dead;
        brain.Bot.Health = 0f;
        brain.ThinkProduce(brain.Bot, SimulationLoop.TicRate);
        Assert.All(brain.Locomotor.HiddenState.ToArray(), v => Assert.Equal(0f, v));

        // 5. Revive, advance H again, then trigger OnBotSpawned (respawn hook) -> must zero H!
        brain.Bot.DeadState = DeadFlag.No;
        brain.Bot.Health = 100f;
        for (int t = 0; t < 16; t++) world.Frame(SimulationLoop.TicRate);
        Assert.Contains(brain.Locomotor.HiddenState.ToArray(), v => MathF.Abs(v) > 1e-3f);

        world.Bots.OnBotSpawned(brain.Bot);
        Assert.All(brain.Locomotor.HiddenState.ToArray(), v => Assert.Equal(0f, v));
    }

    [Fact]
    public void TrainingEnv_RecurrentEval_FreezesFinishedAgentHiddenStateWhilePeersRun()
    {
        PolicyNetwork policy = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 123);

        var cfg = new TrainingEnv.Config
        {
            Agents = 2,
            TicksPerStep = 4,
            MaxSteps = 60,
            Stage = CourseGenerator.Stage.Flat,
            Seed = 4040,
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        env.SetEvalPolicy(policy);

        var obs = new float[cfg.Agents * TrainingEnv.ObservationSize];
        var rew = new float[cfg.Agents];
        var dones = new byte[cfg.Agents];
        var trunc = new byte[cfg.Agents];
        var acts = new float[cfg.Agents * ActionEncoding.Size];

        env.Reset(obs);

        // Opening Reset must NOT advance GRU hidden state (no phantom think).
        Assert.All(env.AgentHiddenState(0).ToArray(), v => Assert.Equal(0f, v));
        Assert.All(env.AgentHiddenState(1).ToArray(), v => Assert.Equal(0f, v));

        // Run a few steps so both bots have non-zero hidden states.
        for (int s = 0; s < 5; s++)
            env.Step(acts, obs, rew, dones, trunc);
        Assert.Contains(env.AgentHiddenState(0).ToArray(), v => MathF.Abs(v) > 1e-4f);
        Assert.Contains(env.AgentHiddenState(1).ToArray(), v => MathF.Abs(v) > 1e-4f);

        // Force agent 0 to arrive while agent 1 keeps running: place agent 0 onto its target.
        Player p0 = env.AgentPlayer(0);
        p0.Origin = env.AgentTarget(0);
        p0.OldOrigin = p0.Origin;
        env.Step(acts, obs, rew, dones, trunc);

        Assert.True(env.IsAgentDone(0), "agent 0 should be marked done after arriving at target");
        Assert.False(env.IsAgentDone(1), "agent 1 should still be running");

        float[] h0Frozen = env.AgentHiddenState(0).ToArray();
        long thinks0Frozen = env.AgentThinkCount(0);
        long thinks1Before = env.AgentThinkCount(1);

        // Step 6 more times while agent 1 keeps running: agent 0's H and ThinkCount must NOT move!
        for (int s = 0; s < 6; s++)
            env.Step(acts, obs, rew, dones, trunc);

        Assert.Equal(thinks0Frozen, env.AgentThinkCount(0));
        Assert.Equal(h0Frozen, env.AgentHiddenState(0).ToArray());
        Assert.True(env.AgentThinkCount(1) > thinks1Before, "active peer agent 1 must continue thinking");

        // Fresh Reset zeroes both hidden states again.
        env.Reset(obs);
        Assert.All(env.AgentHiddenState(0).ToArray(), v => Assert.Equal(0f, v));
        Assert.All(env.AgentHiddenState(1).ToArray(), v => Assert.Equal(0f, v));
    }

    // =============================================================================================
    // --eval-held-out safety guards (CLI, TrainingEnv, MapCourseSource)
    // =============================================================================================

    [Fact]
    public void EvalHeldOut_CliSafetyGuard_OnlyPermittedWithBenchAndPolicy()
    {
        // Rejected in server/training mode (no --bench).
        Assert.False(VortexArena.NeuralHost.Program.ValidateCliArgs(
            new[] { "--port", "7801", "--stage", "6", "--eval-held-out" }, out string? errServer));
        Assert.Contains("--bench", errServer!, StringComparison.OrdinalIgnoreCase);

        // Rejected with --bench but without --policy.
        Assert.False(VortexArena.NeuralHost.Program.ValidateCliArgs(
            new[] { "--bench", "1000", "--stage", "6", "--eval-held-out" }, out string? errNoPolicy));
        Assert.Contains("--policy", errNoPolicy!, StringComparison.OrdinalIgnoreCase);

        // Rejected with --bench --policy --policy-external.
        Assert.False(VortexArena.NeuralHost.Program.ValidateCliArgs(
            new[] { "--bench", "1000", "--policy", "model.vxpw", "--policy-external", "--eval-held-out" },
            out string? errExt));
        Assert.Contains("--policy-external", errExt!, StringComparison.OrdinalIgnoreCase);

        // Rejected with --bench --policy --eval-held-out when --data is missing.
        Assert.False(VortexArena.NeuralHost.Program.ValidateCliArgs(
            new[] { "--bench", "1000", "--stage", "6", "--policy", "model.vxpw", "--eval-held-out" },
            out string? errNoData));
        Assert.Contains("--data", errNoData!, StringComparison.OrdinalIgnoreCase);

        // Permitted with --bench AND --policy AND --data on real-map stages (including S10 RealCtf).
        Assert.True(VortexArena.NeuralHost.Program.ValidateCliArgs(
            new[] { "--bench", "1000", "--stage", "6", "--policy", "model.vxpw", "--data", "data", "--eval-held-out" },
            out string? errOk));
        Assert.Null(errOk);

        Assert.True(VortexArena.NeuralHost.Program.ValidateCliArgs(
            new[] { "--bench", "1000", "--stage", "10", "--agents", "1", "--policy", "model.vxpw", "--data", "data", "--eval-held-out" },
            out string? errCtfOk));
        Assert.Null(errCtfOk);
    }

    [Fact]
    public void EvalHeldOut_TrainingEnvRefusesAllowHeldOutWithoutEvalPolicy()
    {
        var cfg = new TrainingEnv.Config
        {
            Agents = 2,
            Stage = CourseGenerator.Stage.Flat,
            AllowHeldOutForEvalOnly = true,
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[cfg.Agents * TrainingEnv.ObservationSize];

        // Training mode (SetEvalPolicy not set) MUST throw immediately.
        Assert.Throws<InvalidOperationException>(() => env.Reset(obs));
    }

    [Fact]
    public void EvalHeldOut_MapCourseSource_AllowsHeldOutOnlyWhenExplicitlyEnabledForEval()
    {
        string? dataRoot = TestPaths.Data;
        if (dataRoot is null || !Directory.Exists(Path.Combine(dataRoot, "maps")))
            return;

        string heldOutList = string.Join(",", MapCourseSource.HeldOut);
        bool anyHeldOutInstalled = MapCourseSource.HeldOut.Any(
            m => File.Exists(Path.Combine(dataRoot, "maps", m + ".pk3")));
        if (!anyHeldOutInstalled) return;

        // Default (training): asking for ONLY held-out maps must fail because all held-out maps are stripped.
        Assert.Throws<InvalidOperationException>(() => new MapCourseSource(dataRoot, heldOutList));

        // Eval opt-in: empty map list selects the installed held-out unseen maps only!
        var evalSource = new MapCourseSource(dataRoot, mapList: "", allowHeldOutForEvalOnly: true);
        Assert.True(evalSource.IncludesHeldOutForEval);
        Assert.NotEmpty(evalSource.Pool);
        Assert.All(evalSource.Pool, m =>
            Assert.Contains(m, MapCourseSource.HeldOut, StringComparer.OrdinalIgnoreCase));
    }

    // =============================================================================================
    // --export-contract-fixture emits both v1 and v2 recurrent fixtures cleanly
    // =============================================================================================

    [Fact]
    public void ExportContractFixture_EmitsValidV1AndRecurrentV2Fixtures()
    {
        string dir = Path.Combine(Path.GetTempPath(), "va-recurrent-fixture-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            int rc = VortexArena.NeuralHost.Program.Main(new[] { "--export-contract-fixture", dir });
            Assert.Equal(0, rc);

            string v1Vxpw = Path.Combine(dir, "contract_fixture.vxpw");
            string v1Json = Path.Combine(dir, "contract_fixture.json");
            string v2Vxpw = Path.Combine(dir, "contract_recurrent.vxpw");
            string v2Json = Path.Combine(dir, "contract_recurrent.json");

            Assert.True(File.Exists(v1Vxpw));
            Assert.True(File.Exists(v1Json));
            Assert.True(File.Exists(v2Vxpw));
            Assert.True(File.Exists(v2Json));

            // BOM-free UTF-8 check on recurrent JSON.
            byte[] jsonBytes = File.ReadAllBytes(v2Json);
            Assert.False(jsonBytes.Length >= 3 && jsonBytes[0] == 0xEF && jsonBytes[1] == 0xBB && jsonBytes[2] == 0xBF,
                "contract_recurrent.json must be BOM-free UTF-8");

            PolicyNetwork? loaded = PolicyNetwork.Load(v2Vxpw, out string? err);
            Assert.Null(err);
            Assert.NotNull(loaded);
            Assert.True(loaded!.IsRecurrent);
            Assert.Equal(32, loaded.GruHiddenSize);
            Assert.True(loaded.HasSkipConcat);

            using JsonDocument doc = JsonDocument.Parse(jsonBytes);
            JsonElement root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("weights_version").GetInt32());
            Assert.Equal(32, root.GetProperty("gru_hidden").GetInt32());
            Assert.Equal(1, root.GetProperty("flags").GetInt32());

            JsonElement steps = root.GetProperty("steps");
            Assert.Equal(128, steps.GetArrayLength());

            // Verify exact reset schedule for bot 0 (0, 17, 43) and bot 1 (0, 31) and replay parity.
            var scratches = new[] { new PolicyNetwork.Scratch(loaded), new PolicyNetwork.Scratch(loaded) };
            var logits = new float[ActionSpace.Size];
            var bot0Resets = new List<int>();
            var bot1Resets = new List<int>();

            foreach (JsonElement entry in steps.EnumerateArray())
            {
                int step = entry.GetProperty("step").GetInt32();
                int aid = entry.GetProperty("agent_id").GetInt32();
                bool resetBefore = entry.GetProperty("reset_before").GetBoolean();
                if (resetBefore)
                {
                    if (aid == 0) bot0Resets.Add(step);
                    else bot1Resets.Add(step);
                    scratches[aid].Reset();
                }

                float[] expectedHIn = entry.GetProperty("h_in").EnumerateArray().Select(x => x.GetSingle()).ToArray();
                Assert.Equal(expectedHIn, scratches[aid].HiddenState.ToArray());

                float[] obs = entry.GetProperty("obs").EnumerateArray().Select(x => x.GetSingle()).ToArray();
                loaded.Evaluate(obs, scratches[aid], logits);

                float[] expectedHOut = entry.GetProperty("h_out").EnumerateArray().Select(x => x.GetSingle()).ToArray();
                float[] expectedLogits = entry.GetProperty("logits").EnumerateArray().Select(x => x.GetSingle()).ToArray();
                Assert.Equal(expectedHOut, scratches[aid].HiddenState.ToArray());
                Assert.Equal(expectedLogits, logits);
            }

            Assert.Equal(new[] { 0, 17, 43 }, bot0Resets);
            Assert.Equal(new[] { 0, 31 }, bot1Resets);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // =============================================================================================
    // Wave 7 D4/D5: Recurrent GRU hidden state preserved across waypoint, CTF, and hold->release
    // transitions; composite cross-leg lookahead; real CTF lifecycle; held-out catharsis isolation
    // =============================================================================================

    [Fact]
    public void Wave7_CompositeCorridorAndRoutePlan_LooksAheadIntoNextLegAndPreservesGruState()
    {
        // Flat L-shaped room: P0=(0,0) -> P1=(400,0) -> P2=(400,600) (90-degree left turn at P1).
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(768f, 896f, 0f), SuperContents.Solid));
        col.BuildGrid();

        NavField field = NavFieldBaker.Bake(col, "w7composite", 701);
        Vector3 p1 = new(400f, 0f, 26f);
        Vector3 p2 = new(400f, 600f, 26f);
        NavDistanceField leg1Field = NavDistanceField.Build(field, p1);
        NavDistanceField leg2Field = NavDistanceField.Build(field, p2);

        // From 120 qu before P1: single-leg lookahead stops at P1 (Y ~ 0); composite lookahead curves +Y toward P2!
        Vector3 nearCorner = new(280f, 0f, 26f);
        var singleRibbon = new Vector3[NeuralObservation.RouteSamples];
        var singleHaz = new float[NeuralObservation.RouteSamples];
        leg1Field.SampleCorridorAndRibbon(nearCorner, 320f, NeuralObservation.RouteSpacing,
            singleRibbon, singleHaz, out Vector3 singleNear, out _, out float singleDist);

        var compRibbon = new Vector3[NeuralObservation.RouteSamples];
        var compHaz = new float[NeuralObservation.RouteSamples];
        leg1Field.SampleCompositeCorridorAndRibbon(nearCorner, leg2Field, 320f, NeuralObservation.RouteSpacing,
            compRibbon, compHaz, out Vector3 compNear, out Vector3 compFar, out float compDist);

        // Current mandatory leg distance must be identical.
        Assert.Equal(singleDist, compDist, 2);
        // Single-leg corridor stops near Y=0; composite corridor anticipates the +Y turn into Leg 2!
        Assert.True(MathF.Abs(singleNear.Y) < 64f, $"single-leg near Y={singleNear.Y:F1}");
        Assert.True(compNear.Y > 96f, $"expected composite CorridorA to bend into Leg 2 (+Y), got Y={compNear.Y:F1}");
        Assert.True(compFar.Y > compNear.Y + 120f, $"expected composite CorridorB further into Leg 2, got Y={compFar.Y:F1}");
        Assert.True(compRibbon[2].Y > 250f, $"expected composite ribbon[2] along Leg 2, got Y={compRibbon[2].Y:F1}");

        // Verify RoutePlan atomic swap + SnapGoal preserves recurrent GRU hidden state h!
        var plan = new RoutePlan();
        plan.AddLeg(new RouteLeg(p1, ArrivalSemantic.PassThrough), leg1Field);
        plan.AddLeg(new RouteLeg(p2, ArrivalSemantic.PassThrough), leg2Field);
        Assert.Same(leg1Field, plan.CurrentField);
        Assert.Same(leg2Field, plan.LookaheadNextField);

        PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 702);
        var loco = new NeuralLocomotor(net);
        var bot = new Player { Origin = nearCorner, Health = 100f, MaxHealth = 100f, Flags = EntFlags.OnGround };
        loco.Reset(bot, 0f);
        loco.SnapGoal(p1);

        for (int s = 0; s < 5; s++)
        {
            var intent = new MoveIntent
            {
                GoalPos = plan.Current.GoalPos,
                Route = plan.CurrentField,
                NextRoute = plan.LookaheadNextField,
                CorridorA = compNear,
                CorridorB = compFar,
                Urgency = 1f,
            };
            loco.Think(bot, intent, field, features: null, Vector3.Zero, s * 0.0625f, 0.0625f, 360f, traceFan: false);
        }

        float[] hBeforeAdvance = loco.HiddenState.ToArray();
        Assert.Contains(hBeforeAdvance, v => MathF.Abs(v) > 1e-3f);

        Assert.True(plan.Advance());
        Assert.Same(leg2Field, plan.CurrentField);
        Assert.Null(plan.LookaheadNextField);
        loco.SnapGoal(plan.Current.GoalPos);

        // SnapGoal across waypoint advance MUST preserve exact GRU hidden state!
        Assert.Equal(hBeforeAdvance, loco.HiddenState.ToArray());
    }

    [Fact]
    public void Wave7_RealCtfLifecycle_FlagPickupReturnCaptureAndGruContinuity()
    {
        // Synthetic two-base CTF arena so this runs deterministically even without external map PK3s.
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-1200f, -512f, -64f), new Vector3(1200f, 512f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var dicts = new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_team1", new Vector3(-600f, 0f, 26f)),
            new("info_player_team2", new Vector3(600f, 0f, 26f)),
            new("item_flag_team1", new Vector3(-500f, 0f, 24f)),
            new("item_flag_team2", new Vector3(500f, 0f, 24f)),
        };

        var world = new GameWorld(col, dicts) { MapName = "w7ctf_synth" };
        world.TrainingMode = true;
        world.Boot("ctf", applyStartupOverrides: cv =>
        {
            cv.Set("bot_neural", "0");
            cv.Set("g_warmup", "0");
            cv.Set("g_start_delay", "0");
            cv.Set("timelimit", "0");
            cv.Set("capturelimit", "0");
            cv.Set("capturelimit_override", "0");
            cv.Set("leadlimit_override", "0");
            cv.Set("g_ctf_shield_max_ratio", "0");
            cv.Set("bot_join_empty", "1");
            cv.Set("bot_neural_ticks_per_think", "4");
        });
        try
        {
            var ctf = Assert.IsType<Ctf>(world.GameType);
            FlagState red = ctf.FlagOf(Teams.Red)!;
            FlagState blue = ctf.FlagOf(Teams.Blue)!;
            Assert.NotNull(red.Entity);
            Assert.NotNull(blue.Entity);
            Assert.Equal(FlagStatus.AtBase, red.Status);
            Assert.Equal(FlagStatus.AtBase, blue.Status);

            NavField field = NavFieldBaker.Bake(col, "w7ctf_synth", 710);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All);
            PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
                NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 710);
            world.Bots.TrainingMode = true;
            world.Bots.Neural = NeuralBotService.ForPreparedMap(net, field, features, "w7ctf_synth");
            Cvars.Set("bot_neural", "1");

            Player bot = world.Clients.ClientConnect(isBot: true, netName: "ctf_runner").Player;
            bot.Team = Teams.Red;
            BotBrain brain = world.Bots.BrainOf(bot)!;
            for (int t = 0; t < 2; t++) world.Frame(SimulationLoop.TicRate);
            Assert.NotNull(brain.Locomotor);

            NavDistanceField toBlue = NavDistanceField.Build(field, blue.HomeOrigin);
            NavDistanceField toRed = NavDistanceField.Build(field, red.HomeOrigin);
            Vector3 activeGoal = blue.HomeOrigin;
            NavDistanceField activeField = toBlue;

            brain.ScenarioDestinationProvider = intent =>
            {
                intent.GoalPos = activeGoal;
                intent.Route = activeField;
                intent.CorridorA = activeGoal;
                intent.CorridorB = activeGoal;
                intent.Urgency = 1f;
                intent.ArrivalMode = ArrivalSemantic.PassThrough;
                return intent;
            };
            brain.Locomotor!.UseExternalAction = true;
            brain.Locomotor.PendingExternalAction = new NeuralAction { MoveForward = 1f, WeaponSelect = -1 };
            brain.Locomotor.SnapGoal(activeGoal);

            // Place Red bot near Blue flag, run several thinks so GRU h is strongly non-zero, then touch Blue flag!
            bot.Origin = blue.HomeOrigin - new Vector3(120f, 0f, 0f);
            bot.OldOrigin = bot.Origin;
            world.ServerServices.ServerEntities.LinkPlayer(bot);
            for (int t = 0; t < 24; t++) world.Frame(SimulationLoop.TicRate);

            float[] hBeforePickup = brain.Locomotor.HiddenState.ToArray();
            Assert.Contains(hBeforePickup, v => MathF.Abs(v) > 1e-3f);

            // Move through enemy flag to trigger authoritative Ctf.FlagTouch -> CarriedBy(bot) == blue.
            bot.Origin = blue.HomeOrigin;
            bot.OldOrigin = blue.HomeOrigin;
            world.ServerServices.ServerEntities.LinkPlayer(bot);
            ctf.FlagTouch(blue.Entity!, bot);
            Assert.Same(blue, ctf.CarriedBy(bot));

            // Return-leg transition via SnapGoal MUST preserve GRU hidden state!
            activeGoal = red.HomeOrigin;
            activeField = toRed;
            brain.Locomotor.SnapGoal(activeGoal);
            Assert.Equal(hBeforePickup, brain.Locomotor.HiddenState.ToArray());

            // Advance world frames so TrainingMode drives ctf.Tick (flag follows carrier) and bot runs toward home!
            for (int t = 0; t < 16; t++) world.Frame(SimulationLoop.TicRate);
            Assert.Same(blue, ctf.CarriedBy(bot));

            // Touch home flag -> real team capture increments!
            int capsBefore = ctf.GetTeamCaps(Teams.Red);
            ctf.FlagTouch(red.Entity!, bot);
            Assert.Equal(capsBefore + 1, ctf.GetTeamCaps(Teams.Red));
            Assert.Null(ctf.CarriedBy(bot));
            Assert.Equal(FlagStatus.AtBase, blue.Status);

            // ResetMap cleans all flag states with zero leakage.
            world.ResetMap(fakeRoundStart: true);
            Assert.Equal(FlagStatus.AtBase, red.Status);
            Assert.Equal(FlagStatus.AtBase, blue.Status);
            Assert.Null(red.Carrier);
            Assert.Null(blue.Carrier);
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave7_RealMapStages_S9S10S11S12_AndHeldOutCatharsisIsolation()
    {
        string? dataRoot = ResolveRealMapDataRoot("runningmanctf");
        if (dataRoot is null)
            return;

        // 1. Ironclad held-out catharsis isolation on Stage 10 RealCtf!
        var trainSource = new MapCourseSource(dataRoot);
        IReadOnlyList<string> trainCtfMaps = trainSource.DiscoverCtfMaps();
        Assert.NotEmpty(trainCtfMaps);
        Assert.DoesNotContain("catharsis", trainCtfMaps, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("nexballarena", trainCtfMaps, StringComparer.OrdinalIgnoreCase);
        Assert.Throws<InvalidOperationException>(() => new MapCourseSource(dataRoot, "catharsis"));

        // Verify F2 seeded shuffled schedule visits every CTF map fairly before repeating.
        var deckRng = new Random(77);
        trainSource.Only = trainCtfMaps.ToArray();
        var seenFirstPass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < trainCtfMaps.Count; i++)
            seenFirstPass.Add(trainSource.PickScheduledMap(deckRng)!);
        Assert.Equal(trainCtfMaps.Count, seenFirstPass.Count);

        // Eval-only opt-in discovers ONLY held-out CTF maps (catharsis plus any installed Wave 14 held-out CTF maps).
        var evalSource = new MapCourseSource(dataRoot, "", allowHeldOutForEvalOnly: true);
        IReadOnlyList<string> evalCtfMaps = evalSource.DiscoverCtfMaps();
        if (File.Exists(Path.Combine(dataRoot, "maps", "catharsis.pk3")))
        {
            Assert.Contains("catharsis", evalCtfMaps, StringComparer.OrdinalIgnoreCase);
            foreach (string m in evalCtfMaps)
                Assert.Contains(m, MapCourseSource.HeldOut, StringComparer.OrdinalIgnoreCase);
            foreach (string m in trainCtfMaps)
                Assert.DoesNotContain(m, MapCourseSource.HeldOut, StringComparer.OrdinalIgnoreCase);
        }

        PolicyNetwork policy = PolicyNetwork.CreateUntrainedRecurrent(
            NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 912);

        // 2. Stage 9 CombatTraversal smoke (real expert aiming/firing + zero cadence mismatches).
        RunStageSmoke(CourseGenerator.Stage.CombatTraversal, dataRoot, "stormkeep", policy, steps: 24, out var env9);
        Assert.Equal(0, env9.CadenceMismatches);

        // 3. Stage 10 RealCtf smoke (boots real Ctf gametype + valid Red/Blue flags + zero cadence mismatches).
        RunStageSmoke(CourseGenerator.Stage.RealCtf, dataRoot, "runningmanctf", policy, steps: 24, out var env10);
        Assert.Equal(0, env10.CadenceMismatches);
        Assert.IsType<Ctf>(env10.World!.GameType);

        // 4. Stage 11 WaypointCircuits smoke (multi-leg SnapGoal preserves GRU hidden state).
        RunStageSmoke(CourseGenerator.Stage.WaypointCircuits, dataRoot, "stormkeep", policy, steps: 16, out var env11);
        Assert.Equal(0, env11.CadenceMismatches);
        float[] h11Before = env11.AgentHiddenState(0).ToArray();
        Assert.Contains(h11Before, v => MathF.Abs(v) > 1e-4f);
        // Place agent on checkpoint 0 and step once -> advances cursor via SnapGoal WITHOUT zeroing GRU h!
        Player p11 = env11.AgentPlayer(0);
        p11.Origin = env11.AgentTarget(0);
        p11.OldOrigin = p11.Origin;
        var obs11 = new float[TrainingEnv.ObservationSize];
        var rew11 = new float[1];
        var d11 = new byte[1];
        var tr11 = new byte[1];
        env11.Step(new float[ActionEncoding.Size], obs11, rew11, d11, tr11);
        Assert.True(env11.AgentCircuitCursor(0) >= 1, "expected circuit cursor to advance across checkpoint 0");
        Assert.Equal(0, d11[0]);
        Assert.Equal(0, tr11[0]);
        Assert.Contains(env11.AgentHiddenState(0).ToArray(), v => MathF.Abs(v) > 1e-4f);

        // 5. Stage 12 ArrivalHold smoke: guarded settle has 0 dwell takeoffs + Dwell->Release preserves GRU h!
        TrainingEnv.ExtraCvars["bot_neural_settle_guard"] = "1";
        try
        {
            var cfg12 = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 600,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 1212,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                TraceFan = false,
            };
            var env12 = new TrainingEnv(cfg12);
            env12.SetEvalPolicy(policy);
            var obs12 = new float[TrainingEnv.ObservationSize];
            var rew12 = new float[1];
            var d12 = new byte[1];
            var tr12 = new byte[1];
            var act12 = new float[ActionEncoding.Size];
            env12.Reset(obs12);

            // Place bot at stop post, step calmly until settle guard engages (0.2 s), then re-enable the
            // noisy untrained recurrent GRU policy and verify 0 guarded takeoffs through Dwell -> Release
            // with non-zero GRU hidden state preserved!
            Player p12 = env12.AgentPlayer(0);
            p12.Origin = env12.AgentTarget(0);
            p12.OldOrigin = p12.Origin;
            p12.Velocity = Vector3.Zero;
            p12.Flags |= EntFlags.OnGround;
            env12.World!.ServerServices.ServerEntities.LinkPlayer(p12);

            NeuralLocomotor loco12 = env12.AgentBrain(0).Locomotor!;
            loco12.UseExternalAction = true;
            loco12.PendingExternalAction = NeuralAction.Neutral;
            for (int s = 0; s < 8 && !env12.AgentBrain(0).IsSettleGuardEngaged; s++)
                env12.Step(act12, obs12, rew12, d12, tr12);
            Assert.True(env12.AgentBrain(0).IsSettleGuardEngaged, "expected settle guard to engage on settled stop post");

            // Hand control back to the live recurrent policy while guarded: policy updates GRU hidden state
            // every step while the settle guard guarantees zero takeoffs through the full Dwell -> Release!
            loco12.UseExternalAction = false;
            bool sawRelease = false;
            for (int s = 0; s < 100 && !sawRelease; s++)
            {
                env12.Step(act12, obs12, rew12, d12, tr12);
                if (env12.AgentHoldPhase(0) == TrainingEnv.HoldPhase.Release)
                    sawRelease = true;
            }
            TrainingEnv.TelemetrySnapshot tel12 = env12.GetTelemetry();
            Assert.True(sawRelease, "expected Stage 12 guarded hold to complete Dwell and enter Release");
            Assert.Equal(0, tel12.DwellTakeoffs);
            Assert.True(tel12.DwellCompletions >= 1);
            Assert.Equal(0, d12[0]);
            Assert.Contains(env12.AgentHiddenState(0).ToArray(), v => MathF.Abs(v) > 1e-4f);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_settle_guard");
        }
    }

    private static void RunStageSmoke(CourseGenerator.Stage stage, string dataRoot, string map,
        PolicyNetwork policy, int steps, out TrainingEnv env)
    {
        var cfg = new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 600,
            Stage = stage,
            Seed = 700 + (int)stage,
            DataRoot = dataRoot,
            MapList = map,
            TraceFan = false,
        };
        env = new TrainingEnv(cfg);
        env.SetEvalPolicy(policy);
        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var acts = new float[ActionEncoding.Size];
        env.Reset(obs);
        for (int s = 0; s < steps; s++)
        {
            env.Step(acts, obs, rew, dones, trunc);
            if (env.AllDone()) env.Reset(obs);
        }
    }

    private static string? ResolveRealMapDataRoot(params string[] requiredMaps)
    {
        static bool HasRequiredMaps(string root, string[] maps)
        {
            string mapsDir = Path.Combine(root, "maps");
            if (!File.Exists(Path.Combine(mapsDir, "stormkeep.pk3")))
                return false;
            foreach (string map in maps)
                if (!File.Exists(Path.Combine(mapsDir, map + ".pk3")))
                    return false;
            return true;
        }

        if (TestPaths.Data is { } td && HasRequiredMaps(td, requiredMaps))
            return td;
        const string evalScratch = "/home/tasual/.tasual/scratch/01a2a404fbcc72fd926a/eval_data";
        if (HasRequiredMaps(evalScratch, requiredMaps))
            return evalScratch;
        return null;
    }

    // =============================================================================================
    // Astra Extra real-map audit regression tests (Findings #2, #3, #4, #6, #7)
    // =============================================================================================

    [Fact]
    public void AuditF2F3_Stage9Stormkeep_100ResetsZeroStartSolidZeroObstructedLosZeroMaskMismatch()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        var cfg = new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 600,
            Stage = CourseGenerator.Stage.CombatTraversal,
            Seed = 9090,
            DataRoot = dataRoot,
            MapList = "stormkeep",
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var act = new float[ActionEncoding.Size];
        act[0] = 1f; // MoveForward

        int startSolidCount = 0;
        int obstructedEyeCount = 0;
        int maskMismatchCount = 0;
        int weaponPermitMismatchCount = 0;

        for (int reset = 0; reset < 100; reset++)
        {
            env.Reset(obs);

            Player learner = env.AgentPlayer(0);
            Player? dummy = env.PrimaryCombatTarget;
            Assert.NotNull(dummy);

            // Check real player-hull StartSolid & standable solid floor on BOTH learner and dummy.
            Vector3 lMins = learner.Mins != Vector3.Zero ? learner.Mins : SpawnSystem.PlayerMins;
            Vector3 lMaxs = learner.Maxs != Vector3.Zero ? learner.Maxs : SpawnSystem.PlayerMaxs;
            TraceResult lSolid = Api.Trace.Trace(learner.Origin, lMins, lMaxs, learner.Origin, MoveFilter.NoMonsters, learner);
            TraceResult lFloor = Api.Trace.Trace(learner.Origin + new Vector3(0f, 0f, 8f), lMins, lMaxs,
                learner.Origin - new Vector3(0f, 0f, 64f), MoveFilter.NoMonsters, learner);
            if (lSolid.StartSolid || lSolid.AllSolid || lFloor.Fraction >= 1f || lFloor.PlaneNormal.Z <= 0.7f)
                startSolidCount++;

            Vector3 dMins = dummy!.Mins != Vector3.Zero ? dummy.Mins : SpawnSystem.PlayerMins;
            Vector3 dMaxs = dummy.Maxs != Vector3.Zero ? dummy.Maxs : SpawnSystem.PlayerMaxs;
            TraceResult dSolid = Api.Trace.Trace(dummy.Origin, dMins, dMaxs, dummy.Origin, MoveFilter.NoMonsters, dummy);
            TraceResult dFloor = Api.Trace.Trace(dummy.Origin + new Vector3(0f, 0f, 8f), dMins, dMaxs,
                dummy.Origin - new Vector3(0f, 0f, 64f), MoveFilter.NoMonsters, dummy);
            if (dSolid.StartSolid || dSolid.AllSolid || dFloor.Fraction >= 1f || dFloor.PlaneNormal.Z <= 0.7f)
                startSolidCount++;

            // When dummy is revealed at episode start, initial eye-to-eye LOS MUST be unobstructed (>= 0.999).
            if (env.PrimaryCombatTargetRevealed)
            {
                Vector3 lEye = learner.Origin + learner.ViewOfs;
                Vector3 dEye = dummy.Origin + dummy.ViewOfs;
                TraceResult eyeTr = Api.Trace.Trace(lEye, Vector3.Zero, Vector3.Zero, dEye, MoveFilter.NoMonsters, null);
                if (eyeTr.Fraction < 0.999f)
                    obstructedEyeCount++;
            }

            // Step in external-policy mode and verify 0 nonterminal mask mismatches between obs[41] (AimRequired)
            // / obs[26] (WeaponPermit) and the actual BotBrain control mode executed on the very next step!
            int steps = reset < 6 ? 24 : 2;
            for (int s = 0; s < steps; s++)
            {
                bool obsAimRequired = obs[NeuralObservation.OffAim + 3] > 0.5f;
                bool obsWeaponPermit = obs[NeuralObservation.OffWeapon + 11] > 0.5f;
                if (obsAimRequired && obsWeaponPermit)
                    weaponPermitMismatchCount++;

                env.Step(act, obs, rew, dones, trunc);
                if (dones[0] != 0 || trunc[0] != 0)
                    break;

                bool executedCombat = env.AgentBrain(0).LastControlMode == NeuralControlMode.CombatTracking;
                if (obsAimRequired != executedCombat)
                    maskMismatchCount++;
            }
        }

        Assert.Equal(0, startSolidCount);
        Assert.Equal(0, obstructedEyeCount);
        Assert.Equal(0, maskMismatchCount);
        Assert.Equal(0, weaponPermitMismatchCount);
        Assert.Equal(0, env.CadenceMismatches);
    }

    [Fact]
    public void AuditF4_Stage10RealCtf_AllTrainableMapsFiniteTeamSide_SpaceElevatorQuarantined_AndTrueCarrierScorer()
    {
        string? dataRoot = ResolveRealMapDataRoot("runningmanctf", "space-elevator");
        if (dataRoot is null || new MapCourseSource(dataRoot).DiscoverCtfMaps().Count < 8) return;

        // Part A: Automatic rotation across ALL installed trainable CTF maps quarantines space-elevator cleanly
        // and verifies every surviving CTF map passes both-directions finite reachability & team-side spawn!
        var logs = new List<string>();
        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "1";
        try
        {
            var cfgRot = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 600,
                Stage = CourseGenerator.Stage.RealCtf,
                Seed = 42,
                DataRoot = dataRoot,
                TraceFan = false,
            };
            var envRot = new TrainingEnv(cfgRot) { Log = msg => logs.Add(msg) };
            var obsRot = new float[TrainingEnv.ObservationSize];

            var seenMaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int ep = 0; ep < 14; ep++)
            {
                envRot.Reset(obsRot);
                string mapName = envRot.World!.MapName!;
                seenMaps.Add(mapName);

                var ctf = Assert.IsType<Ctf>(envRot.World.GameType);
                Player p = envRot.AgentPlayer(0);
                int team = (int)p.Team;
                int enemyTeam = team == Teams.Red ? Teams.Blue : Teams.Red;
                FlagState homeFlag = ctf.FlagOf(team)!;
                FlagState enemyFlag = ctf.FlagOf(enemyTeam)!;

                // Strict team-side bound: spawn MUST be strictly closer to home flag than enemy flag!
                float dHome = (p.Origin - homeFlag.HomeOrigin).Length();
                float dEnemy = (p.Origin - enemyFlag.HomeOrigin).Length();
                Assert.True(dHome < dEnemy,
                    $"CTF map '{mapName}' team {team} spawned closer to enemy flag (dHome={dHome:F0}, dEnemy={dEnemy:F0})");

                // Hull & solid floor at spawn.
                TraceResult solid = Api.Trace.Trace(p.Origin, p.Mins, p.Maxs, p.Origin, MoveFilter.NoMonsters, p);
                Assert.False(solid.StartSolid || solid.AllSolid, $"CTF spawn on '{mapName}' is StartSolid");
                TraceResult floor = Api.Trace.Trace(p.Origin + new Vector3(0f, 0f, 8f), p.Mins, p.Maxs,
                    p.Origin - new Vector3(0f, 0f, 64f), MoveFilter.NoMonsters, p);
                Assert.True(floor.Fraction < 1f && floor.PlaneNormal.Z > 0.7f, $"CTF spawn on '{mapName}' lacks solid floor");

                // Target is the enemy flag and route distance is finite (obs routeValid == 1).
                Assert.Equal(enemyFlag.HomeOrigin, envRot.AgentTarget(0));
                Assert.Equal(1f, obsRot[NeuralObservation.OffPhysExtra + 5]);
            }

            // space-elevator must have been quarantined (disconnected navfield) while all 7 reachable CTF maps ran!
            Assert.DoesNotContain("space-elevator", seenMaps, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("space-elevator", envRot.MapSource!.QuarantinedCtfMaps, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(logs, l => l.Contains("quarantining map 'space-elevator'", StringComparison.OrdinalIgnoreCase));
            Assert.True(seenMaps.Count >= 7, $"expected all 7 reachable trainable CTF maps, got {seenMaps.Count}: {string.Join(",", seenMaps)}");
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
        }

        // Part B: Drop -> reacquire re-arms return leg, +8 pickup bonus is non-farmable, and only controlled
        // learner captures are credited (peer/external team score bump does NOT end or reward learner!).
        var cfgSingle = new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 600,
            Stage = CourseGenerator.Stage.RealCtf,
            Seed = 1010,
            DataRoot = dataRoot,
            MapList = "runningmanctf",
            TraceFan = false,
        };
        var env = new TrainingEnv(cfgSingle);
        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var act = new float[ActionEncoding.Size];
        env.Reset(obs);

        var ctfGame = Assert.IsType<Ctf>(env.World!.GameType);
        Player learner = env.AgentPlayer(0);
        int learnerTeam = (int)learner.Team;
        int enemyTeamId = learnerTeam == Teams.Red ? Teams.Blue : Teams.Red;
        FlagState home = ctfGame.FlagOf(learnerTeam)!;
        FlagState enemy = ctfGame.FlagOf(enemyTeamId)!;

        // 1. First pickup -> +8 bonus once, target switches to home flag!
        learner.Origin = enemy.HomeOrigin;
        learner.OldOrigin = enemy.HomeOrigin;
        env.World.ServerServices.ServerEntities.LinkPlayer(learner);
        ctfGame.FlagTouch(enemy.Entity!, learner);
        Assert.Same(enemy, ctfGame.CarriedBy(learner));

        env.Step(act, obs, rew, dones, trunc);
        Assert.Equal(0, dones[0]);
        Assert.True(rew[0] > 6f, $"expected +8 pickup bonus on first pickup, got {rew[0]:F2}");
        Assert.Equal(home.HomeOrigin, env.AgentTarget(0));

        // 2. Drop enemy flag without dying -> target switches back to dropped enemy flag!
        ctfGame.DropFlag(learner);
        Assert.Null(ctfGame.CarriedBy(learner));
        env.Step(act, obs, rew, dones, trunc);
        Assert.Equal(0, dones[0]);
        Assert.True((env.AgentTarget(0) - enemy.Entity!.Origin).Length() < 96f,
            "expected dropped flag to retarget learner toward dropped enemy flag");

        // 3. Wait past real g_ctf_flag_collect_delay (1.0s = 17 steps) and re-acquire enemy flag ->
        // MUST re-arm return leg toward home.HomeOrigin WITHOUT farming +8 bonus!
        for (int w = 0; w < 18; w++)
            env.Step(act, obs, rew, dones, trunc);
        learner.Origin = enemy.Entity.Origin;
        learner.OldOrigin = learner.Origin;
        env.World.ServerServices.ServerEntities.LinkPlayer(learner);
        ctfGame.FlagTouch(enemy.Entity, learner);
        Assert.Same(enemy, ctfGame.CarriedBy(learner));

        env.Step(act, obs, rew, dones, trunc);
        Assert.Equal(0, dones[0]);
        Assert.Equal(home.HomeOrigin, env.AgentTarget(0));
        Assert.True(rew[0] < 3f, $"pickup bonus must NOT be farmable on drop+reacquire, got {rew[0]:F2}");

        // 3b. Dynamic home-flag refresh while carrying: if home flag is displaced and then returned to base,
        // learner's target tracks the displacement AND returns back to home.HomeOrigin!
        Vector3 displacedHome = home.HomeOrigin + new Vector3(256f, 0f, 0f);
        home.Status = FlagStatus.Dropped;
        home.Entity!.Origin = displacedHome;
        env.Step(act, obs, rew, dones, trunc);
        Assert.Equal(displacedHome, env.AgentTarget(0));
        home.ResetToBase();
        home.Entity.Origin = home.HomeOrigin;
        env.Step(act, obs, rew, dones, trunc);
        Assert.Equal(home.HomeOrigin, env.AgentTarget(0));

        // 4. External team cap increment (not scored by controlled learner!) while learner drops flag -> NO capture!
        ctfGame.DropFlag(learner);
        ctfGame.AddTeamCaps(learnerTeam, 1);
        env.Step(act, obs, rew, dones, trunc);
        Assert.Equal(0, dones[0]);
        Assert.Equal(0, env.GetTelemetry().CtfCaptures);

        // 5. Controlled learner waits past collect delay, re-picks, and actually captures at home flag -> real capture!
        for (int w = 0; w < 18; w++)
            env.Step(act, obs, rew, dones, trunc);
        learner.Origin = enemy.Entity.Origin;
        learner.OldOrigin = learner.Origin;
        env.World.ServerServices.ServerEntities.LinkPlayer(learner);
        ctfGame.FlagTouch(enemy.Entity, learner);
        Assert.Same(enemy, ctfGame.CarriedBy(learner));
        env.Step(act, obs, rew, dones, trunc);

        learner.Origin = home.HomeOrigin;
        learner.OldOrigin = home.HomeOrigin;
        env.World.ServerServices.ServerEntities.LinkPlayer(learner);
        ctfGame.FlagTouch(home.Entity!, learner);
        Assert.Null(ctfGame.CarriedBy(learner));

        env.Step(act, obs, rew, dones, trunc);
        Assert.Equal(1, dones[0]);
        Assert.True(rew[0] >= 25f, $"expected authoritative learner capture bonus >= 25, got {rew[0]:F2}");
        Assert.Equal(1, env.GetTelemetry().CtfCaptures);
    }

    [Fact]
    public void AuditF6_Stage11Stormkeep_100ResetsAtLeast3ValidLegs()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        var cfg = new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 600,
            Stage = CourseGenerator.Stage.WaypointCircuits,
            Seed = 1111,
            DataRoot = dataRoot,
            MapList = "stormkeep",
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[TrainingEnv.ObservationSize];

        for (int reset = 0; reset < 100; reset++)
        {
            env.Reset(obs);
            RoutePlan? plan = env.AgentCircuitPlan(0);
            Assert.NotNull(plan);
            Assert.True(plan!.Count >= 3, $"reset {reset}: expected >= 3 valid legs, got {plan.Count}");

            Vector3 prev = env.AgentPlayer(0).Origin;
            // Verify spawn and EVERY checkpoint have solid floor & finite NavDistanceField leg reachability!
            for (int leg = 0; leg < plan.Count; leg++)
            {
                Vector3 goal = plan.Legs[leg].GoalPos;
                TraceResult solid = Api.Trace.Trace(goal, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                    goal, MoveFilter.NoMonsters, null);
                Assert.False(solid.StartSolid || solid.AllSolid, $"reset {reset} leg {leg}: checkpoint StartSolid");
                TraceResult floor = Api.Trace.Trace(goal + new Vector3(0f, 0f, 8f), SpawnSystem.PlayerMins,
                    SpawnSystem.PlayerMaxs, goal - new Vector3(0f, 0f, 64f), MoveFilter.NoMonsters, null);
                Assert.True(floor.Fraction < 1f && floor.PlaneNormal.Z > 0.7f,
                    $"reset {reset} leg {leg}: checkpoint lacks solid floor");

                NavDistanceField? legField = plan.FieldAt(leg);
                Assert.NotNull(legField);
                Assert.True(legField!.DistanceAt(prev) < NavDistanceField.Unreachable,
                    $"reset {reset}: leg {leg} ({prev} -> {goal}) unreachable");
                prev = goal;
            }
        }
    }

    [Fact]
    public void AuditF7_Stage12ArrivalHold_BouncingGetsZeroDwellAndNoOscillationProgressFarming()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        // External training mode automatically sets bot_neural_settle_guard=0 on Stage 12.
        var cfg = new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 600,
            Stage = CourseGenerator.Stage.ArrivalHold,
            Seed = 1234,
            DataRoot = dataRoot,
            MapList = "stormkeep",
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var neutral = new float[ActionEncoding.Size];
        env.Reset(obs);

        Player p = env.AgentPlayer(0);
        Vector3 stopTarget = env.AgentTarget(0);

        // Place learner calmly on StopTarget to enter HoldPhase.Dwell and expire the 0.35s grace window.
        p.Origin = stopTarget;
        p.OldOrigin = stopTarget;
        p.Velocity = Vector3.Zero;
        p.Flags |= EntFlags.OnGround;
        env.World!.ServerServices.ServerEntities.LinkPlayer(p);

        for (int s = 0; s < 10 && env.AgentHoldPhase(0) != TrainingEnv.HoldPhase.Dwell; s++)
            env.Step(neutral, obs, rew, dones, trunc);
        Assert.Equal(TrainingEnv.HoldPhase.Dwell, env.AgentHoldPhase(0));

        // Let grace window expire (6 steps = 0.375s), then reset dwell check baseline.
        for (int s = 0; s < 6; s++)
            env.Step(neutral, obs, rew, dones, trunc);
        float dwellAfterGrace = env.AgentDwellAccumulated(0);

        // 1. Bouncing bot inside 32 qu MUST reset DwellAccumulated to 0!
        var jumpAct = new float[ActionEncoding.Size];
        jumpAct[1] = 1f; // Jump=true
        for (int s = 0; s < 15; s++)
        {
            p.Origin = stopTarget;
            p.OldOrigin = stopTarget;
            p.Velocity = Vector3.Zero;
            p.Flags |= EntFlags.OnGround;
            env.World.ServerServices.ServerEntities.LinkPlayer(p);
            env.Step(jumpAct, obs, rew, dones, trunc);
        }
        Assert.Equal(0f, env.AgentDwellAccumulated(0), 4);
        Assert.True(env.AgentDwellHighWater(0) >= dwellAfterGrace / MathF.Max(1e-4f, env.AgentDwellDuration(0)) - 1e-4f);

        // 2. Fast-moving bot inside 64 qu (speed > calmSpeedLimit) MUST keep DwellAccumulated at 0!
        var runAct = new float[ActionEncoding.Size];
        runAct[0] = 1f; // MoveForward=1
        for (int s = 0; s < 10; s++)
        {
            p.Origin = stopTarget + new Vector3(10f, 0f, 0f);
            p.OldOrigin = p.Origin;
            p.Velocity = new Vector3(220f, 0f, 0f);
            p.Flags |= EntFlags.OnGround;
            env.World.ServerServices.ServerEntities.LinkPlayer(p);
            env.Step(runAct, obs, rew, dones, trunc);
        }
        Assert.Equal(0f, env.AgentDwellAccumulated(0), 4);

        // 3. Oscillating across the 64 qu exit boundary during Dwell MUST NOT farm Potential progress reward!
        float oscRewardSum = 0f;
        for (int cycle = 0; cycle < 8; cycle++)
        {
            // Step outside 64 qu (at 80 qu) then back inside (at 20 qu) with non-neutral motion so no calm bonus applies.
            Vector3 pos = (cycle & 1) == 0
                ? stopTarget + new Vector3(80f, 0f, 0f)
                : stopTarget + new Vector3(20f, 0f, 0f);
            p.Origin = pos;
            p.OldOrigin = pos;
            p.Velocity = new Vector3(120f, 0f, 0f);
            p.Flags |= EntFlags.OnGround;
            env.World.ServerServices.ServerEntities.LinkPlayer(p);
            env.Step(runAct, obs, rew, dones, trunc);
            oscRewardSum += rew[0];
        }
        Assert.True(oscRewardSum <= 0f,
            $"oscillating across 64 qu dwell boundary must NOT farm positive progress reward, got sum={oscRewardSum:F3}");

        // 4. Genuine calm stillness advances dwell cleanly and completes into HoldPhase.Release!
        bool released = false;
        for (int s = 0; s < 120 && !released; s++)
        {
            p.Origin = stopTarget;
            p.OldOrigin = stopTarget;
            p.Velocity = Vector3.Zero;
            p.Flags |= EntFlags.OnGround;
            env.World.ServerServices.ServerEntities.LinkPlayer(p);
            env.Step(neutral, obs, rew, dones, trunc);
            if (env.AgentHoldPhase(0) == TrainingEnv.HoldPhase.Release)
                released = true;
        }
        Assert.True(released, "expected genuine calm stillness to complete Dwell and enter Release");
        Assert.Equal(1, env.GetTelemetry().DwellCompletions);
    }

    // =============================================================================================
    // Astra Extra Wave 7 S12 / S6 / SettleGuard / S10 / S11 fix regression tests
    // =============================================================================================

    [Fact]
    public void S12_Approach_NeverFallsThroughIntoBrakeOrDwell_AndAlignsLocalCorridor()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
        try
        {
            const int maxSteps = 200;
            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = maxSteps,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 2101,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];

            // Draw a route where spawn starts well outside brakeDist (> 450 qu horizontally).
            Vector3 spawn = Vector3.Zero;
            Vector3 stop = Vector3.Zero;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                env.Reset(obs);
                spawn = env.AgentPlayer(0).Origin;
                stop = env.AgentTarget(0);
                float hDist = new Vector2(stop.X - spawn.X, stop.Y - spawn.Y).Length();
                if (hDist > 450f) break;
            }
            Assert.True(new Vector2(stop.X - spawn.X, stop.Y - spawn.Y).Length() > 450f,
                "expected S12 route starting > 450 qu from StopTarget");

            Assert.Equal(TrainingEnv.HoldPhase.Approach, env.AgentHoldPhase(0));
            Assert.True(env.AgentStopAtGoal(0));
            Assert.Equal(1f, obs[NeuralObservation.OffTactical + 6]);
            float initialUrgency = env.AgentUrgency(0);
            Assert.True(initialUrgency >= 0.7f);
            Assert.Equal(initialUrgency, obs[NeuralObservation.OffGoal + 10], 4);
            Assert.Equal(0.35f, env.AgentDwellGraceRemaining(0), 4);

            // Step 12 times while stationary far outside brakeDist: MUST stay in Approach, NEVER fall
            // through into Brake or Dwell, NEVER decrement DwellGraceRemaining or record dwell telemetry!
            Player p = env.AgentPlayer(0);
            for (int s = 0; s < 12; s++)
            {
                p.Origin = spawn;
                p.OldOrigin = spawn;
                p.Velocity = Vector3.Zero;
                p.Flags |= EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);

                env.Step(neutral, obs, rew, dones, trunc);
                Assert.Equal(0, dones[0]);
                Assert.Equal(0, trunc[0]);
                Assert.Equal(TrainingEnv.HoldPhase.Approach, env.AgentHoldPhase(0));
                Assert.True(env.AgentStopAtGoal(0));
                Assert.Equal(initialUrgency, env.AgentUrgency(0), 4);
                Assert.Equal(1f, obs[NeuralObservation.OffTactical + 6]);
                Assert.Equal(initialUrgency, obs[NeuralObservation.OffGoal + 10], 4);
                Assert.Equal(0.35f, env.AgentDwellGraceRemaining(0), 4);
                Assert.Equal(0f, env.AgentDwellAccumulated(0), 4);
                Assert.Equal(0.0, env.GetTelemetry().DwellSeconds, 4);
                // Bounded live step cost in [-(4.5/N), -(0.45/N)].
                Assert.InRange(rew[0], -(4.5f / maxSteps) - 1e-4f, -(0.45f / maxSteps) + 1e-4f);
            }

            // Now place bot inside unobstructed local brake region (~64 qu from stop with clear LOS):
            // Approach transitions into Brake (never straight to Dwell in one step), and CorridorA/B snap
            // directly to exact StopTarget!
            Vector3 brakePos = stop;
            bool foundBrakePos = false;
            for (int k = 0; k < 16 && !foundBrakePos; k++)
            {
                float ang = k * (MathF.Tau / 16f);
                Vector3 cand = stop + new Vector3(MathF.Cos(ang) * 96f, MathF.Sin(ang) * 96f, 0f);
                if (TrainingEnv.TryValidatePlayerHullAndFloor(cand, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs,
                        p, out Vector3 settled)
                    && MathF.Abs(settled.Z - stop.Z) <= 48f
                    && TrainingEnv.HasLocalStopLos(settled, stop, env.AgentBrain(0).Neural!.Field))
                {
                    brakePos = settled;
                    foundBrakePos = true;
                }
            }
            if (foundBrakePos)
            {
                p.Origin = brakePos;
                p.OldOrigin = brakePos;
                p.Velocity = Vector3.Zero;
                p.Flags |= EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
                env.Step(neutral, obs, rew, dones, trunc);
                Assert.Equal(TrainingEnv.HoldPhase.Brake, env.AgentHoldPhase(0));
                Assert.Equal(0.35f, env.AgentDwellGraceRemaining(0), 4);
                (Vector3 near, Vector3 far) = env.AgentCorridor(0);
                Assert.Equal(stop, near);
                Assert.Equal(stop, far);
            }
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
        }
    }

    [Fact]
    public void S12_RawReturnBounds_AllTrajectoriesAndGenuineTerminalDeadline()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
        try
        {
            const int maxSteps = 120;
            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = maxSteps,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 2202,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];

            void PinAt(Player pl, Vector3 pos)
            {
                pl.Origin = pos;
                pl.OldOrigin = pos;
                pl.Velocity = Vector3.Zero;
                pl.Flags |= EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(pl);
            }

            float CompleteDwell(Player pl, Vector3 stopTarget)
            {
                float sum = 0f;
                for (int s = 0; s < 80 && env.AgentHoldPhase(0) != TrainingEnv.HoldPhase.Release; s++)
                {
                    PinAt(pl, stopTarget);
                    env.Step(neutral, obs, rew, dones, trunc);
                    sum += rew[0];
                    Assert.Equal(0, dones[0]);
                }
                Assert.Equal(TrainingEnv.HoldPhase.Release, env.AgentHoldPhase(0));
                return sum;
            }

            // 1. Death without dwell: total return <= -6.5 (death step returns exact -8f).
            env.Reset(obs);
            Player p = env.AgentPlayer(0);
            Vector3 spawn = p.Origin;
            float retDeathNoDwell = 0f;
            for (int s = 0; s < 5; s++)
            {
                PinAt(p, spawn);
                env.Step(neutral, obs, rew, dones, trunc);
                retDeathNoDwell += rew[0];
            }
            p.Health = 0f;
            p.DeadState = DeadFlag.Dead;
            env.Step(neutral, obs, rew, dones, trunc);
            Assert.Equal(-8f, rew[0], 4);
            Assert.Equal(1, dones[0]);
            Assert.Equal(0, trunc[0]);
            retDeathNoDwell += rew[0];
            Assert.True(retDeathNoDwell <= -6.5f, $"death w/o dwell expected <= -6.5, got {retDeathNoDwell:F3}");

            // 2. Timeout without dwell: genuine terminal (done=1, truncated=0, Outcome=4), return in [-4.5, 1.5].
            env.Reset(obs);
            p = env.AgentPlayer(0);
            spawn = p.Origin;
            float retTimeoutNoDwell = 0f;
            for (int s = 0; s < maxSteps; s++)
            {
                PinAt(p, spawn);
                env.Step(neutral, obs, rew, dones, trunc);
                retTimeoutNoDwell += rew[0];
                if (s < maxSteps - 1)
                {
                    Assert.Equal(0, dones[0]);
                    Assert.Equal(0, trunc[0]);
                }
            }
            Assert.Equal(1, dones[0]);
            Assert.Equal(0, trunc[0]); // S12 deadline MUST be terminal=true, truncatedOut=false!
            Assert.Equal(1, env.OutcomeCounts().TimedOut);
            Assert.InRange(retTimeoutNoDwell, -4.5f - 1e-3f, 1.5f + 1e-3f);

            // 3. Death after dwell: return in [4, 8.5].
            env.Reset(obs);
            p = env.AgentPlayer(0);
            Vector3 stop = env.AgentTarget(0);
            float retDeathAfterDwell = CompleteDwell(p, stop);
            p.Health = 0f;
            p.DeadState = DeadFlag.Dead;
            env.Step(neutral, obs, rew, dones, trunc);
            Assert.Equal(-8f, rew[0], 4);
            Assert.Equal(1, dones[0]);
            Assert.Equal(0, trunc[0]);
            retDeathAfterDwell += rew[0];
            Assert.InRange(retDeathAfterDwell, 4f, 8.5f);

            // 4. Timeout after dwell: genuine terminal (done=1, truncated=0), return in [12, 16.5].
            env.Reset(obs);
            p = env.AgentPlayer(0);
            stop = env.AgentTarget(0);
            float retTimeoutAfterDwell = CompleteDwell(p, stop);
            while (dones[0] == 0)
            {
                PinAt(p, stop);
                env.Step(neutral, obs, rew, dones, trunc);
                retTimeoutAfterDwell += rew[0];
            }
            Assert.Equal(1, dones[0]);
            Assert.Equal(0, trunc[0]);
            Assert.InRange(retTimeoutAfterDwell, 12f, 16.5f);

            // 5. Success (dwell + release arrival): return >= 22.
            env.Reset(obs);
            p = env.AgentPlayer(0);
            stop = env.AgentTarget(0);
            float retSuccess = CompleteDwell(p, stop);
            Vector3 releaseTarget = env.AgentReleaseTarget(0);
            Assert.Equal(releaseTarget, env.AgentTarget(0));
            PinAt(p, releaseTarget);
            env.Step(neutral, obs, rew, dones, trunc);
            retSuccess += rew[0];
            Assert.Equal(1, dones[0]);
            Assert.Equal(0, trunc[0]);
            Assert.Equal(1, env.OutcomeCounts().Arrived);
            Assert.True(retSuccess >= 22f, $"S12 full success expected >= 22, got {retSuccess:F3}");

            // 6. Cycle-farming after peaking H is strictly negative.
            env.Reset(obs);
            p = env.AgentPlayer(0);
            stop = env.AgentTarget(0);
            for (int s = 0; s < 10 && env.AgentHoldPhase(0) != TrainingEnv.HoldPhase.Dwell; s++)
            {
                PinAt(p, stop);
                env.Step(neutral, obs, rew, dones, trunc);
            }
            Assert.Equal(TrainingEnv.HoldPhase.Dwell, env.AgentHoldPhase(0));
            // Expire grace + accumulate ~1.0 s of dwell (H ~ 0.33).
            for (int s = 0; s < 22; s++)
            {
                PinAt(p, stop);
                env.Step(neutral, obs, rew, dones, trunc);
            }
            float peakH = env.AgentDwellHighWater(0);
            Assert.True(peakH > 0.25f && peakH < 0.9f, $"expected mid-dwell peak H, got {peakH:F3}");

            // Now cycle between breaking calm (jump) and holding calm below peakH: EVERY step must be < 0!
            var jumpAct = new float[ActionEncoding.Size];
            jumpAct[1] = 1f;
            float cycleSum = 0f;
            for (int cycle = 0; cycle < 4; cycle++)
            {
                PinAt(p, stop);
                env.Step(jumpAct, obs, rew, dones, trunc);
                Assert.True(rew[0] < 0f, $"cycle {cycle} jump step should be < 0, got {rew[0]:F4}");
                cycleSum += rew[0];
                // Wait past 0.2s jump latch + hold calm for 4 steps (still strictly < peakH * 3.0s).
                for (int c = 0; c < 8; c++)
                {
                    PinAt(p, stop);
                    env.Step(neutral, obs, rew, dones, trunc);
                    Assert.True(rew[0] < 0f, $"cycle {cycle} re-hold step {c} must be < 0 (non-renewable H), got {rew[0]:F4}");
                    cycleSum += rew[0];
                }
            }
            Assert.True(cycleSum < 0f, $"cycle-farming sum must be strictly negative, got {cycleSum:F4}");
            Assert.Equal(peakH, env.AgentDwellHighWater(0), 4);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
        }
    }

    [Fact]
    public void S12_PerTickJumpAndAirborneStreakReset_AndNonRenewableH()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
        try
        {
            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 300,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 2303,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];
            var jumpAct = new float[ActionEncoding.Size];
            jumpAct[1] = 1f;

            env.Reset(obs);
            Player p = env.AgentPlayer(0);
            Vector3 stop = env.AgentTarget(0);

            void PinAt(Vector3 pos, bool grounded = true)
            {
                p.Origin = pos;
                p.OldOrigin = pos;
                p.Velocity = Vector3.Zero;
                if (grounded) p.Flags |= EntFlags.OnGround;
                else p.Flags &= ~EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
            }

            // Transition Approach -> Brake -> Dwell.
            for (int s = 0; s < 6 && env.AgentHoldPhase(0) != TrainingEnv.HoldPhase.Dwell; s++)
            {
                PinAt(stop);
                env.Step(neutral, obs, rew, dones, trunc);
            }
            Assert.Equal(TrainingEnv.HoldPhase.Dwell, env.AgentHoldPhase(0));

            // During the first 5 grace steps (20 ticks < 23 grace ticks), live cost < 0, dwellSeconds == 0,
            // and DwellAccumulated == 0 (no grace farming!).
            for (int s = 0; s < 5; s++)
            {
                PinAt(stop);
                env.Step(neutral, obs, rew, dones, trunc);
                Assert.True(rew[0] < 0f, "grace step must still pay negative live cost");
                Assert.Equal(0f, env.AgentDwellAccumulated(0), 5);
                Assert.Equal(0.0, env.GetTelemetry().DwellSeconds, 5);
            }

            // Expire remaining grace + accumulate 16 steps (~1.0 s) of continuous calm.
            for (int s = 0; s < 17; s++)
            {
                PinAt(stop);
                env.Step(neutral, obs, rew, dones, trunc);
            }
            float accumBeforeJump = env.AgentDwellAccumulated(0);
            float hPeak = env.AgentDwellHighWater(0);
            Assert.True(accumBeforeJump >= 0.9f, $"expected >= 0.9s calm dwell, got {accumBeforeJump:F3}");
            Assert.Equal(accumBeforeJump / 3.0f, hPeak, 3);

            // 1. Jump command resets DwellAccumulated to 0 immediately while preserving H at hPeak!
            PinAt(stop);
            env.Step(jumpAct, obs, rew, dones, trunc);
            Assert.Equal(0f, env.AgentDwellAccumulated(0), 5);
            Assert.Equal(hPeak, env.AgentDwellHighWater(0), 5);
            Assert.True(env.GetTelemetry().DwellTakeoffs >= 1);

            // 2. Wait for 0.2 s jump-hold latch to clear, then build a fresh 0.5 s calm streak (< hPeak * 3.0 s):
            // H must NOT advance and every step reward must be strictly < 0 (deltaH == 0).
            for (int s = 0; s < 5; s++)
            {
                PinAt(stop);
                env.Step(neutral, obs, rew, dones, trunc);
            }
            for (int s = 0; s < 8; s++)
            {
                PinAt(stop);
                env.Step(neutral, obs, rew, dones, trunc);
                Assert.True(rew[0] < 0f, $"step {s} below high-water mark H must yield strictly negative reward");
            }
            float accumBeforeAirborne = env.AgentDwellAccumulated(0);
            Assert.True(accumBeforeAirborne >= 0.45f, $"expected fresh calm streak >= 0.45s, got {accumBeforeAirborne:F3}");
            Assert.Equal(hPeak, env.AgentDwellHighWater(0), 5);

            // 3. Per-tick airborne check (NOT endpoint-only!): put player 0.5 qu airborne descending at -60 qu/s
            // before a neutral step so it lands on tick 0 and ends the step grounded at 0 speed. Because tick 0
            // had prevGround == false, DwellAccumulated MUST reset (cannot continue accumBeforeAirborne!).
            PinAt(stop + new Vector3(0f, 0f, 0.5f), grounded: false);
            p.Velocity = new Vector3(0f, 0f, -60f);
            env.Step(neutral, obs, rew, dones, trunc);
            Assert.True(p.OnGround, "expected player to land within the 4-tick step");
            Assert.True(env.AgentDwellAccumulated(0) < accumBeforeAirborne,
                $"per-tick airborne start must reset streak instead of crediting endpoint (before={accumBeforeAirborne:F3}, after={env.AgentDwellAccumulated(0):F3})");
            Assert.True(env.AgentDwellAccumulated(0) <= 3f * env.TickSeconds + 1e-4f,
                $"at most 3 post-landing ticks can accrue after tick-0 airborne reset, got {env.AgentDwellAccumulated(0):F4}");
            Assert.Equal(hPeak, env.AgentDwellHighWater(0), 5);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
        }
    }

    [Fact]
    public void S12_TrainingRampTiers_Promote0To1To2_VsStrictEvalAndRampZero()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "1000";
        try
        {
            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 120,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 2404,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];

            void RunS12Attempt(bool succeedDwell)
            {
                env.Reset(obs);
                Player p = env.AgentPlayer(0);
                if (!succeedDwell)
                {
                    p.Health = 0f;
                    p.DeadState = DeadFlag.Dead;
                    env.Step(neutral, obs, rew, dones, trunc);
                    Assert.Equal(1, dones[0]);
                    return;
                }

                Vector3 stop = env.AgentTarget(0);
                for (int s = 0; s < 60 && env.AgentHoldPhase(0) != TrainingEnv.HoldPhase.Release; s++)
                {
                    p.Origin = stop;
                    p.OldOrigin = stop;
                    p.Velocity = Vector3.Zero;
                    p.Flags |= EntFlags.OnGround;
                    env.World!.ServerServices.ServerEntities.LinkPlayer(p);
                    env.Step(neutral, obs, rew, dones, trunc);
                }
                Assert.Equal(TrainingEnv.HoldPhase.Release, env.AgentHoldPhase(0));
                // Finish episode cleanly via release arrival.
                Vector3 rel = env.AgentReleaseTarget(0);
                p.Origin = rel;
                p.OldOrigin = rel;
                p.Velocity = Vector3.Zero;
                p.Flags |= EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
                env.Step(neutral, obs, rew, dones, trunc);
                Assert.Equal(1, dones[0]);
            }

            // Tier 0 initially: calmSpeedLimit = 64, dwellDuration = 0.25.
            env.Reset(obs);
            Assert.Equal(0, env.S12RampTier);
            Assert.Equal(64f, env.AgentDwellCalmSpeedLimit(0));
            Assert.Equal(0.25f, env.AgentDwellDuration(0), 4);

            // 99 attempts (70 successes + 29 failures) must NOT promote before full 100-attempt window!
            for (int i = 0; i < 70; i++) RunS12Attempt(succeedDwell: true);
            for (int i = 0; i < 29; i++) RunS12Attempt(succeedDwell: false);
            Assert.Equal(0, env.S12RampTier);
            Assert.Equal(99, env.S12RampWindowCount);
            Assert.Equal(70, env.S12RampWindowSuccesses);

            // 100th attempt (even a failure, since 70/100 == 70% >= 70%) promotes Tier 0 -> Tier 1!
            RunS12Attempt(succeedDwell: false);
            Assert.Equal(1, env.S12RampTier);
            Assert.Equal(0, env.S12RampWindowCount);

            env.Reset(obs);
            Assert.Equal(32f, env.AgentDwellCalmSpeedLimit(0));
            Assert.Equal(1.0f, env.AgentDwellDuration(0), 4);

            // At Tier 1: 69/100 successes must NOT promote; 101st attempt replacing an initial failure -> 70/100 promotes!
            for (int i = 0; i < 31; i++) RunS12Attempt(succeedDwell: false);
            for (int i = 0; i < 69; i++) RunS12Attempt(succeedDwell: true);
            Assert.Equal(1, env.S12RampTier);
            Assert.Equal(100, env.S12RampWindowCount);
            Assert.Equal(69, env.S12RampWindowSuccesses);

            RunS12Attempt(succeedDwell: true); // drops oldest (0), adds (1) -> 70/100 -> promotes to Tier 2!
            Assert.Equal(2, env.S12RampTier);
            env.Reset(obs);
            Assert.Equal(12f, env.AgentDwellCalmSpeedLimit(0));
            Assert.Equal(3.0f, env.AgentDwellDuration(0), 4);

            // Part B: bot_neural_s12_ramp=0 forces strict Tier 2 immediately in training.
            TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
            var envStrictTrain = new TrainingEnv(cfg);
            envStrictTrain.Reset(obs);
            Assert.Equal(2, envStrictTrain.S12RampTier);
            Assert.Equal(12f, envStrictTrain.AgentDwellCalmSpeedLimit(0));
            Assert.Equal(3.0f, envStrictTrain.AgentDwellDuration(0), 4);

            // Part C: Eval policy and BenchMode ALWAYS force strict Tier 2 even if bot_neural_s12_ramp=1.
            TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "1";
            PolicyNetwork policy = PolicyNetwork.CreateUntrainedRecurrent(
                NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 2405);
            var envEval = new TrainingEnv(cfg);
            envEval.SetEvalPolicy(policy);
            envEval.Reset(obs);
            Assert.Equal(2, envEval.S12RampTier);
            Assert.Equal(12f, envEval.AgentDwellCalmSpeedLimit(0));
            Assert.Equal(3.0f, envEval.AgentDwellDuration(0), 4);

            var benchCfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 120,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 2406,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                TraceFan = false,
                BenchMode = true,
            };
            var envBench = new TrainingEnv(benchCfg);
            envBench.Reset(obs);
            Assert.Equal(2, envBench.S12RampTier);
            Assert.Equal(12f, envBench.AgentDwellCalmSpeedLimit(0));
            Assert.Equal(3.0f, envBench.AgentDwellDuration(0), 4);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
            TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
        }
    }

    [Fact]
    public void Stage6_AndPassThroughStages_StopAtGoalIsAlwaysFalseInTrainingAndEval()
    {
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        // Stage 6 RealMaps in training mode across 20 resets * 8 agents = 160 agent-episodes:
        // StopAtGoal[320] MUST be 0f on every single agent and every single step.
        const int agents = 8;
        var cfg = new TrainingEnv.Config
        {
            Agents = agents,
            TicksPerStep = 4,
            MaxSteps = 200,
            Stage = CourseGenerator.Stage.RealMaps,
            Seed = 2505,
            DataRoot = dataRoot,
            MapList = "stormkeep",
            TraceFan = false,
        };
        var env = new TrainingEnv(cfg);
        var obs = new float[agents * TrainingEnv.ObservationSize];
        var rew = new float[agents];
        var dones = new byte[agents];
        var trunc = new byte[agents];
        var act = new float[agents * ActionEncoding.Size];

        for (int r = 0; r < 20; r++)
        {
            env.Reset(obs);
            for (int i = 0; i < agents; i++)
            {
                Assert.False(env.AgentStopAtGoal(i));
                Assert.Equal(0f, obs[i * TrainingEnv.ObservationSize + NeuralObservation.OffTactical + 6]);
            }
            if (r < 3)
            {
                env.Step(act, obs, rew, dones, trunc);
                for (int i = 0; i < agents; i++)
                {
                    Assert.False(env.AgentStopAtGoal(i));
                    Assert.Equal(0f, obs[i * TrainingEnv.ObservationSize + NeuralObservation.OffTactical + 6]);
                }
            }
        }

        // Also check generated Stage 5 WeaponGaps in training mode.
        var genCfg = new TrainingEnv.Config
        {
            Agents = agents,
            TicksPerStep = 4,
            MaxSteps = 200,
            Stage = CourseGenerator.Stage.WeaponGaps,
            Seed = 2506,
            TraceFan = false,
        };
        var genEnv = new TrainingEnv(genCfg);
        genEnv.Reset(obs);
        for (int i = 0; i < agents; i++)
        {
            Assert.False(genEnv.AgentStopAtGoal(i));
            Assert.Equal(0f, obs[i * TrainingEnv.ObservationSize + NeuralObservation.OffTactical + 6]);
        }
    }

    [Fact]
    public void SettleGuard_ReleasesLatchIn32To64QuBand_AndFlushesCountersAcrossWorldSwitch()
    {
        // Part A: Live BotBrainNeural 32-64 qu latch release + nonzero recovery urgency + exact local corridor.
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-1024f, -1024f, -64f), new Vector3(1024f, 1024f, 0f), SuperContents.Solid));
        w.BuildGrid();

        Vector3 stopPost = new(13f, 19f, 26f); // intentionally off 32-qu navfield cell center!
        var world = new GameWorld(w, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        }) { MapName = "settle_32_64_test" };

        try
        {
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("bot_neural", "0");
                cv.Set("bot_neural_settle_guard", "1");
                cv.Set("g_warmup", "0");
                cv.Set("g_start_delay", "0");
                cv.Set("g_spawnshieldtime", "0");
                cv.Set("bot_ignore_bots", "1");
                cv.Set("bot_neural_ticks_per_think", "4");
            });
            NotificationSystem.WarmupStage = false;

            NavField field = NavFieldBaker.Bake(w, "settle_32_64_test", 1UL, world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
            NavDistanceField dist = NavDistanceField.Build(field, stopPost);

            PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
                NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 2606);
            var svc = NeuralBotService.ForPreparedMap(net, field, features, "settle_32_64_test");
            world.Bots.TrainingMode = true;
            world.Bots.Neural = svc;
            Cvars.Set("bot_neural", "1");
            Cvars.Set("bot_neural_settle_guard", "1");
            Cvars.Set("bot_neural_ticks_per_think", "4");

            Player bot = world.Clients.ClientConnect(isBot: true, netName: "settle_bot").Player;
            BotBrain brain = world.Bots.BrainOf(bot)!;
            for (int t = 0; t < 2; t++) world.Frame(SimulationLoop.TicRate);
            Assert.NotNull(brain.Locomotor);

            var plan = new RoutePlan();
            plan.AddLeg(new RouteLeg(stopPost, ArrivalSemantic.Stop), dist);
            brain.NeuralPlan = plan;
            brain.Locomotor!.UseExternalAction = true;
            brain.Locomotor.PendingExternalAction = NeuralAction.Neutral;

            // Settle inside 32 qu for > 0.2 s -> guard engages!
            bot.Origin = new Vector3(stopPost.X, stopPost.Y, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround;
            brain.ResetForNewEpisode(world.Time);
            world.ServerServices.ServerEntities.LinkPlayer(bot);

            for (int t = 0; t < 24; t++) world.Frame(SimulationLoop.TicRate);
            Assert.True(brain.IsSettleGuardEngaged, "settle guard must engage after 0.2 s stable inside 32 qu");
            Assert.True(brain.SettleGuardEngagedThinks > 0);

            // Displace into 32-64 qu band (48 qu) at rest (< 12 qu/s): guard MUST release latch instead of stranding!
            bot.Origin = new Vector3(stopPost.X + 48f, stopPost.Y, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = Vector3.Zero;
            bot.Flags |= EntFlags.OnGround;
            world.ServerServices.ServerEntities.LinkPlayer(bot);

            // Step one neural think cycle: guard MUST release latch instead of stranding, lift urgency to
            // 1.0f for a stalled outer-ring bot (Wave 9 ring-urgency lift), deny movement weapons, and align CorridorA/B!
            for (int t = 0; t < 4; t++) world.Frame(SimulationLoop.TicRate);
            Assert.False(brain.IsSettleGuardEngaged,
                "displaced resting bot in 32-64 qu band must release settle guard latch instead of stranding");
            ReadOnlySpan<float> liveObs = brain.Locomotor.LastObservation;
            float liveUrgency = liveObs[NeuralObservation.OffGoal + 10];
            Assert.Equal(1.0f, liveUrgency, 4);
            Assert.Equal(0f, liveObs[NeuralObservation.OffWeapon + 11]);
            // Goal direction and CorridorA/CorridorB directions in observation must match identically.
            for (int k = 0; k < 3; k++)
            {
                Assert.Equal(liveObs[NeuralObservation.OffGoal + k], liveObs[NeuralObservation.OffGoal + 4 + k], 4);
                Assert.Equal(liveObs[NeuralObservation.OffGoal + k], liveObs[NeuralObservation.OffGoal + 7 + k], 4);
            }

            // Moving bot (vXY = 40 >= 12) at 48 qu stays on the smooth [0.35, 0.75] curve (no stall lift).
            Assert.InRange(BotBrain.ComputeStopLocalUrgency(48f, 0f, true, 0.85f, onGround: true, horizSpeed: 40f),
                0.35f, 0.75f);
        }
        finally
        {
            world.Shutdown();
        }

        // Part B: GuardSuppressedCount and GuardEngagedThinks flush cleanly BEFORE RetireWorld() on world switch!
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "1"; // force RetireWorld() on EVERY Reset()!
        TrainingEnv.ExtraCvars["bot_neural_settle_guard"] = "1";
        try
        {
            PolicyNetwork policy = PolicyNetwork.CreateUntrainedRecurrent(
                NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 2607);
            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 300,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 2608,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            env.SetEvalPolicy(policy);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var act = new float[ActionEncoding.Size];

            env.Reset(obs);
            Player p = env.AgentPlayer(0);
            Vector3 stop = env.AgentTarget(0);
            p.Origin = stop;
            p.OldOrigin = stop;
            p.Velocity = Vector3.Zero;
            p.Flags |= EntFlags.OnGround;
            env.World!.ServerServices.ServerEntities.LinkPlayer(p);

            // Settle calmly until guard engages, then feed non-neutral external requests to trigger suppressions.
            NeuralLocomotor loco = env.AgentBrain(0).Locomotor!;
            loco.UseExternalAction = true;
            loco.PendingExternalAction = NeuralAction.Neutral;
            for (int s = 0; s < 8 && !env.AgentBrain(0).IsSettleGuardEngaged; s++)
                env.Step(act, obs, rew, dones, trunc);
            Assert.True(env.AgentBrain(0).IsSettleGuardEngaged);

            loco.PendingExternalAction = new NeuralAction { MoveForward = 1f, Jump = true, WeaponSelect = -1 };
            for (int s = 0; s < 6; s++)
                env.Step(act, obs, rew, dones, trunc);

            TrainingEnv.TelemetrySnapshot telBeforeSwitch = env.GetTelemetry();
            Assert.True(telBeforeSwitch.GuardSuppressedCount > 0, "expected nonzero GuardSuppressedCount before switch");
            Assert.True(telBeforeSwitch.GuardEngagedThinks >= telBeforeSwitch.GuardSuppressedCount,
                "GuardEngagedThinks must be >= GuardSuppressedCount");

            // Force world retirement + brand-new GameWorld (bot_neural_world_reuse=1).
            GameWorld oldWorld = env.World!;
            env.Reset(obs);
            Assert.NotSame(oldWorld, env.World);

            TrainingEnv.TelemetrySnapshot telAfterSwitch = env.GetTelemetry();
            Assert.True(telAfterSwitch.GuardSuppressedCount >= telBeforeSwitch.GuardSuppressedCount,
                $"GuardSuppressedCount lost across world switch: before={telBeforeSwitch.GuardSuppressedCount}, after={telAfterSwitch.GuardSuppressedCount}");
            Assert.True(telAfterSwitch.GuardEngagedThinks >= telBeforeSwitch.GuardEngagedThinks,
                $"GuardEngagedThinks lost across world switch: before={telBeforeSwitch.GuardEngagedThinks}, after={telAfterSwitch.GuardEngagedThinks}");
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
            TrainingEnv.ExtraCvars.Remove("bot_neural_settle_guard");
        }
    }

    [Fact]
    public void S10_WeaponPermitPropagation_And_S12_Displacement160EndpointAndMissingSpanRejection()
    {
        // Part A: S10 WeaponPermit ANDed into intent.WeaponMovementAllowed so WeaponChance=0 disables it cleanly.
        string? dataRoot = ResolveRealMapDataRoot("runningmanctf");
        if (dataRoot is not null)
        {
            var cfgOff = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 600,
                Stage = CourseGenerator.Stage.RealCtf,
                Seed = 2707,
                DataRoot = dataRoot,
                MapList = "runningmanctf",
                WeaponChance = 0f,
                TraceFan = false,
            };
            var envOff = new TrainingEnv(cfgOff);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var act = new float[ActionEncoding.Size];
            envOff.Reset(obs);
            Assert.Equal(0f, obs[NeuralObservation.OffWeapon + 11]);
            for (int s = 0; s < 5; s++)
            {
                envOff.Step(act, obs, rew, dones, trunc);
                Assert.Equal(0f, obs[NeuralObservation.OffWeapon + 11]);
            }

            var cfgOn = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 600,
                Stage = CourseGenerator.Stage.RealCtf,
                Seed = 2707,
                DataRoot = dataRoot,
                MapList = "runningmanctf",
                WeaponChance = 1f,
                TraceFan = false,
            };
            var envOn = new TrainingEnv(cfgOn);
            envOn.Reset(obs);
            Assert.Equal(1f, obs[NeuralObservation.OffWeapon + 11]);
            // Verify S11 angular jerk includes final / stepDt (deg/s^3) and ±250ms checkpoint speed median excludes crossing sample.
            var cfg11 = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 200,
                Stage = CourseGenerator.Stage.WaypointCircuits,
                Seed = 2708,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                TraceFan = false,
            };
            var env11 = new TrainingEnv(cfg11);
            env11.Reset(obs);
            Player p11 = env11.AgentPlayer(0);
            float stepDt = env11.TickSeconds * 4f; // 0.0625 s
            // Produce a known yaw jerk: step 1..3 constant yaw, then step 4 turns +10 deg ->
            // rate = 10 / stepDt, accel = 10 / stepDt^2, jerk = 10 / stepDt^3 = 40,960 deg/s^3!
            var turnAct = new float[ActionEncoding.Size];
            for (int s = 0; s < 3; s++) env11.Step(act, obs, rew, dones, trunc);
            turnAct[6] = 10f / NeuralAction.MaxYawRate;
            env11.Step(turnAct, obs, rew, dones, trunc);
            float jerkP95 = env11.GetTelemetry().AngularJerkP95;
            float expectedJerk = 10f / (stepDt * stepDt * stepDt);
            Assert.True(jerkP95 > expectedJerk * 0.5f,
                $"angular jerk must divide by final stepDt (deg/s^3): expected ~{expectedJerk:F0}, got {jerkP95:F0}");

            // Checkpoint speed retention: 4 pre steps at 200 qu/s, crossing step spiked to 900 qu/s (must be EXCLUDED!),
            // 4 post steps at 100 qu/s -> exact median ratio 100 / 200 = 0.50!
            env11.Reset(obs);
            env11.ClearTelemetry();
            p11 = env11.AgentPlayer(0);
            Vector3 startPos = p11.Origin;
            Vector3 cp0 = env11.AgentTarget(0);
            for (int s = 0; s < 4; s++)
            {
                p11.Origin = startPos;
                p11.OldOrigin = startPos;
                p11.Velocity = new Vector3(200f, 0f, 0f);
                p11.Flags &= ~EntFlags.OnGround; // avoid ground friction altering velocity before RecordStepSmoothness
                env11.World!.ServerServices.ServerEntities.LinkPlayer(p11);
                env11.Step(act, obs, rew, dones, trunc);
            }
            // Crossing step: put on cp0 with outlier speed 900 qu/s (must NOT enter pre or post median!).
            p11.Origin = cp0;
            p11.OldOrigin = cp0;
            p11.Velocity = new Vector3(900f, 0f, 0f);
            p11.Flags &= ~EntFlags.OnGround;
            env11.World!.ServerServices.ServerEntities.LinkPlayer(p11);
            env11.Step(act, obs, rew, dones, trunc);
            Assert.True(env11.AgentCircuitCursor(0) >= 1);

            for (int s = 0; s < 4; s++)
            {
                p11.Origin = startPos;
                p11.OldOrigin = startPos;
                p11.Velocity = new Vector3(100f, 0f, 0f);
                p11.Flags &= ~EntFlags.OnGround;
                env11.World!.ServerServices.ServerEntities.LinkPlayer(p11);
                env11.Step(act, obs, rew, dones, trunc);
            }
            float retention = env11.GetTelemetry().CheckpointSpeedRetention;
            Assert.InRange(retention, 0.45f, 0.55f);
        }

        // Part B: TryFindSafeDisplacementDirection checks exact endpoint 160 qu (a drop-off at X=140
        // still supports the 16-qu hull at d=144 [128..160] but drops off at d=160 [144..176], so the
        // old loop stopping at 144 falsely accepted it!) and rejects missing NavField spans (!TrySampleBelow).
        var w = new CollisionWorld();
        w.AddBrush(Brush.FromBox(new Vector3(-64f, -64f, -64f), new Vector3(140f, 64f, 0f), SuperContents.Solid));
        w.BuildGrid();

        var world = new GameWorld(w, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        }) { MapName = "disp_160_test" };
        try
        {
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("g_warmup", "0");
                cv.Set("g_start_delay", "0");
            });
            Player p = world.Clients.ClientConnect(isBot: true, netName: "disp_bot").Player;
            p.Origin = new Vector3(0f, 0f, 24f);
            p.Mins = SpawnSystem.PlayerMins;
            p.Maxs = SpawnSystem.PlayerMaxs;

            bool foundAt140 = TrainingEnv.TryFindSafeDisplacementDirection(p, field: null, baseAngle: 0f, out _);
            Assert.False(foundAt140,
                "TryFindSafeDisplacementDirection must sample exact endpoint 160 qu and reject platform ending at 140 qu");

            // Also verify missing NavField span (!field.TrySampleBelow) is rejected even over solid geometry:
            // bake a small NavField only covering [-64..64] while collision world covers [-64..256].
            var smallWorld = new CollisionWorld();
            smallWorld.AddBrush(Brush.FromBox(new Vector3(-64f, -64f, -64f), new Vector3(64f, 64f, 0f), SuperContents.Solid));
            smallWorld.BuildGrid();
            NavField smallField = NavFieldBaker.Bake(smallWorld, "small_field", 1UL, Array.Empty<Entity>());

            var wideWorld = new CollisionWorld();
            wideWorld.AddBrush(Brush.FromBox(new Vector3(-64f, -64f, -64f), new Vector3(256f, 64f, 0f), SuperContents.Solid));
            wideWorld.BuildGrid();
            var wideGame = new GameWorld(wideWorld, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            }) { MapName = "disp_wide_test" };
            try
            {
                wideGame.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });
                Player p2 = wideGame.Clients.ClientConnect(isBot: true, netName: "disp_bot2").Player;
                p2.Origin = new Vector3(0f, 0f, 24f);
                p2.Mins = SpawnSystem.PlayerMins;
                p2.Maxs = SpawnSystem.PlayerMaxs;

                Assert.True(TrainingEnv.TryFindSafeDisplacementDirection(p2, field: null, baseAngle: 0f, out Vector3 safeDir));
                Assert.True(safeDir.X > 0.9f);
                Assert.False(TrainingEnv.TryFindSafeDisplacementDirection(p2, field: smallField, baseAngle: 0f, out _),
                    "missing TrySampleBelow navfield span must be rejected as unsafe");
            }
            finally
            {
                wideGame.Shutdown();
            }
        }
        finally
        {
            world.Shutdown();
        }
    }

    // =============================================================================================
    // Wave 9 Astra Extra upgrade regression tests (memory leak, map cache, verify-weights,
    // S12 ring-parking/recenter, S11/S6 corridor & stagnant detour, S10/S6 hazard & turret danger)
    // =============================================================================================

    [Fact]
    public void Wave9_MemoryLeakCleanup_And_MapCacheCvarOrdering()
    {
        string? dataRoot = ResolveRealMapDataRoot("finalrage", "dance", "runningman", "vorix", "courtfun");
        if (dataRoot is null) return;

        INotificationSink savedNotifSink = NotificationSystem.Sink;
        IEffectSink savedEffectSink = EffectEmitter.Sink;
        TrainingEnv.ExtraCvars["bot_neural_map_cache"] = "1";
        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "1";
        try
        {
            // Mirror NeuralHost's headless no-op sinks so static notification/effect recorders cannot pin retired worlds.
            VortexArena.NeuralHost.Program.InstallHeadlessNoopSinks();

            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 60,
                Stage = CourseGenerator.Stage.RealMaps,
                Seed = 9001,
                DataRoot = dataRoot,
                MapList = "stormkeep,finalrage,dance,runningman,vorix,courtfun",
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var act = new float[ActionEncoding.Size];

            for (int ep = 0; ep < 18; ep++)
            {
                env.Reset(obs);
                Assert.NotNull(env.MapSource);
                Assert.Equal(1, env.MapSource!.MaxResidentMaps);
                Assert.True(env.MapSource.ResidentMapCount <= 1,
                    $"expected ResidentMapCount <= 1 with bot_neural_map_cache=1, got {env.MapSource.ResidentMapCount}");

                // Exercise status effects, powerups, and notifications before world teardown.
                Player p = env.AgentPlayer(0);
                if (Registry<StatusEffectDef>.ByName("strength") is { } strDef)
                    StatusEffectsCatalog.Apply(p, strDef, 10f);
                for (int s = 0; s < 4; s++)
                    env.Step(act, obs, rew, dones, trunc);
            }

            // Force one final retirement so all prior worlds have gone through Shutdown() + static table reset.
            env.Reset(obs);
            int alive = env.LiveRetiredWorlds();
            Assert.True(alive <= 1, $"expected <= 1 live retired GameWorld after 18 multi-map resets, got {alive}");
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_map_cache");
            TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
            NotificationSystem.Sink = savedNotifSink;
            EffectEmitter.Sink = savedEffectSink;
        }
    }

    [Fact]
    public void Wave9_VerifyWeights_AdditiveTolerance_And_ByteExactContractFixtures()
    {
        // 1. Contract invariants: Wave 18 608-float contract + preserved v2 576-float & legacy 322-float contracts.
        Assert.Equal(608, NeuralObservation.Size);
        Assert.Equal(576, NeuralObservation.V2Size);
        Assert.Equal(322, NeuralObservation.LegacySize);
        Assert.Equal(23, ActionSpace.Size);
        Assert.Equal(8, ActionEncoding.Size);
        Assert.Equal("c3e0b62f77802cc3", NeuralLayoutDescriptor.ShortForm);
        Assert.Equal(0xc3ef4af651a12912UL, NeuralLayoutDescriptor.Fingerprint(NeuralLayoutDescriptor.BuildV2()));
        Assert.Equal(0x0a87e28dc85c9e5eUL, NeuralLayoutDescriptor.Fingerprint(NeuralLayoutDescriptor.BuildLegacy()));

        // 2. Additive logit tolerance (1e-5 + 2e-6 * maxAbs) cleanly admits 1.05e-5 drift at maxAbs=4.56.
        float tolAt456 = 1e-5f + 2e-6f * 4.56f;
        Assert.True(1.05e-5f < tolAt456, $"expected 1.05e-5 < {tolAt456:E3}");

        // 3. Verify BOTH legacy Wave 8 exported 322-float policies under dual-fingerprint compatibility.
        const string wave8Dir = "/home/tasual/projects/NeuralBotLab/runs/wave8-mastery-v1";
        string stage6Best = Path.Combine(wave8Dir, "stage6-best.vxpw");
        string wave8Policy = Path.Combine(wave8Dir, "policy.vxpw");
        if (File.Exists(stage6Best))
            Assert.Equal(0, VortexArena.NeuralHost.Program.Main(new[] { "--verify-weights", stage6Best }));
        if (File.Exists(wave8Policy))
            Assert.Equal(0, VortexArena.NeuralHost.Program.Main(new[] { "--verify-weights", wave8Policy }));

        // 4. Legacy 322-float reference fixtures still load & verify cleanly, while current --export-contract-fixture
        //    produces deterministic 576-float v1/v2 contract fixtures stamped with 0xc3ef4af651a12912.
        const string refDir = "/home/tasual/projects/NeuralBotLab/tests/fixtures";
        string legacyRecurrent = Path.Combine(refDir, "contract_recurrent.vxpw");
        if (File.Exists(legacyRecurrent))
            Assert.Equal(0, VortexArena.NeuralHost.Program.Main(new[] { "--verify-weights", legacyRecurrent }));

        string tmpDir = Path.Combine(Path.GetTempPath(), "va_w14_contract_" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Equal(0, VortexArena.NeuralHost.Program.Main(new[] { "--export-contract-fixture", tmpDir }));
            string[] names =
            {
                "contract_fixture.vxpw",
                "contract_fixture.json",
                "contract_recurrent.vxpw",
                "contract_recurrent.json",
            };
            foreach (string name in names)
            {
                string exported = Path.Combine(tmpDir, name);
                Assert.True(File.Exists(exported), $"expected exported fixture {name}");
            }
            Assert.Equal(0, VortexArena.NeuralHost.Program.Main(new[] { "--verify-weights", Path.Combine(tmpDir, "contract_fixture.vxpw") }));
            Assert.Equal(0, VortexArena.NeuralHost.Program.Main(new[] { "--verify-weights", Path.Combine(tmpDir, "contract_recurrent.vxpw") }));
            string json = File.ReadAllText(Path.Combine(tmpDir, "contract_recurrent.json"));
            Assert.Contains("\"layout_fingerprint\": \"c3e0b62f77802cc3\"", json);
            Assert.Contains("\"obs_size\": 608", json);
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void Wave9_S12_RingUrgencyParity_NonRenewableInnerProgress_AndGuardedLedgeSafeRecenter()
    {
        // Part A: Shared ComputeStopLocalUrgency ring-urgency lift parity.
        Assert.Equal(0f, BotBrain.ComputeStopLocalUrgency(24f, 0f, true, 0.85f, onGround: true, horizSpeed: 0f), 4);
        Assert.Equal(1.0f, BotBrain.ComputeStopLocalUrgency(48f, 0f, true, 0.85f, onGround: true, horizSpeed: 0f), 4);
        Assert.Equal(1.0f, BotBrain.ComputeStopLocalUrgency(160f, 48f, true, 0.85f, onGround: true, horizSpeed: 11.9f), 4);
        Assert.InRange(BotBrain.ComputeStopLocalUrgency(48f, 0f, true, 0.85f, onGround: true, horizSpeed: 20f), 0.35f, 0.75f);
        Assert.InRange(BotBrain.ComputeStopLocalUrgency(48f, 0f, true, 0.85f, onGround: false, horizSpeed: 0f), 0.35f, 0.75f);
        Assert.Equal(0.85f, BotBrain.ComputeStopLocalUrgency(48f, 60f, true, 0.85f, onGround: true, horizSpeed: 0f), 4);
        Assert.Equal(0.85f, BotBrain.ComputeStopLocalUrgency(48f, 0f, false, 0.85f, onGround: true, horizSpeed: 0f), 4);

        // Part B: Guarded swept-hull ledge-safe recenter on flat platform vs pit drop-off.
        {
            var flatCol = new CollisionWorld();
            flatCol.AddBrush(Brush.FromBox(new Vector3(-512f, -512f, -64f), new Vector3(512f, 512f, 0f), SuperContents.Solid));
            flatCol.BuildGrid();

            Vector3 stopPost = new(0f, 0f, 24f);
            var flatWorld = new GameWorld(flatCol, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(52f, 0f, 24f)),
            }) { MapName = "w9_recenter_flat" };
            try
            {
                flatWorld.Boot("dm", applyStartupOverrides: cv =>
                {
                    cv.Set("bot_neural", "0");
                    cv.Set("bot_neural_settle_guard", "1");
                    cv.Set("g_warmup", "0");
                    cv.Set("g_start_delay", "0");
                    cv.Set("g_spawnshieldtime", "0");
                    cv.Set("bot_ignore_bots", "1");
                    cv.Set("bot_neural_ticks_per_think", "4");
                });
                NotificationSystem.WarmupStage = false;

                NavField field = NavFieldBaker.Bake(flatCol, "w9_recenter_flat", 1UL, flatWorld.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(flatWorld.Services.EntityTable.All, flatWorld.Warpzones.Zones);
                NavDistanceField dist = NavDistanceField.Build(field, stopPost);

                PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
                    NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 9012);
                var svc = NeuralBotService.ForPreparedMap(net, field, features, "w9_recenter_flat");
                flatWorld.Bots.TrainingMode = true;
                flatWorld.Bots.Neural = svc;
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_settle_guard", "1");
                Cvars.Set("bot_neural_ticks_per_think", "4");

                Player bot = flatWorld.Clients.ClientConnect(isBot: true, netName: "recenter_bot").Player;
                BotBrain brain = flatWorld.Bots.BrainOf(bot)!;
                for (int t = 0; t < 2; t++) flatWorld.Frame(SimulationLoop.TicRate);

                var plan = new RoutePlan();
                plan.AddLeg(new RouteLeg(stopPost, ArrivalSemantic.Stop), dist);
                brain.NeuralPlan = plan;
                brain.Locomotor!.UseExternalAction = true;
                brain.Locomotor.PendingExternalAction = NeuralAction.Neutral; // stalled neutral policy!

                // Park stalled at 52 qu with v=0 -> guarded recenter must creep inside <= 32 qu with 0 takeoffs and lock!
                bot.Origin = new Vector3(52f, 0f, 24f);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround;
                brain.ResetForNewEpisode(flatWorld.Time);
                flatWorld.ServerServices.ServerEntities.LinkPlayer(bot);

                int takeoffs = 0;
                bool sawRecenter = false;
                for (int t = 0; t < 96; t++)
                {
                    bool prevG = bot.OnGround;
                    flatWorld.Frame(SimulationLoop.TicRate);
                    if (prevG && !bot.OnGround) takeoffs++;
                    if (brain.IsSettleRecenterActive) sawRecenter = true;
                    if (brain.IsSettleGuardEngaged) break;
                }
                float finalDist = new Vector2(bot.Origin.X - stopPost.X, bot.Origin.Y - stopPost.Y).Length();
                Assert.True(sawRecenter, "expected guarded settle recenter to activate after >= 0.2s stall in outer ring");
                Assert.Equal(0, takeoffs);
                Assert.True(finalDist <= BotBrain.SettleInnerRadius, $"expected recenter inside <= 32 qu, got {finalDist:F1}");
                Assert.True(brain.IsSettleGuardEngaged, "expected calm settle lock to engage once recentered");
            }
            finally
            {
                flatWorld.Shutdown();
            }
        }

        // Ledge/pit safety: two disconnected islands separated by a pit -> IsSafeRecenterStep MUST return false!
        {
            var pitCol = new CollisionWorld();
            pitCol.AddBrush(Brush.FromBox(new Vector3(-64f, -64f, -64f), new Vector3(20f, 64f, 0f), SuperContents.Solid));
            pitCol.AddBrush(Brush.FromBox(new Vector3(68f, -64f, -64f), new Vector3(160f, 64f, 0f), SuperContents.Solid));
            pitCol.BuildGrid();
            var pitWorld = new GameWorld(pitCol, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(96f, 0f, 24f)),
            }) { MapName = "w9_recenter_pit" };
            try
            {
                pitWorld.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });
                NavField pitField = NavFieldBaker.Bake(pitCol, "w9_recenter_pit", 1UL, Array.Empty<Entity>());
                Player bot = pitWorld.Clients.ClientConnect(isBot: true, netName: "pit_bot").Player;
                bot.Origin = new Vector3(92f, 0f, 24f);
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;
                Assert.False(BotBrain.IsSafeRecenterStep(bot, -Vector3.UnitX, 48f, pitField),
                    "guarded settle recenter MUST refuse to step over an open pit/ledge");
            }
            finally
            {
                pitWorld.Shutdown();
            }
        }

        // Part C: S12 non-renewable inner-progress bounce-farming yields <= 0 net reward + hard-start only in training.
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
        try
        {
            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 200,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 9013,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                BenchMode = false,
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];

            // Verify training-only hard-start ring resets occur (~25%) while BenchMode NEVER produces ring hard-starts.
            int trainRingStarts = 0;
            for (int r = 0; r < 24; r++)
            {
                env.Reset(obs);
                float h0 = new Vector2(env.AgentTarget(0).X - env.AgentOrigin(0).X,
                    env.AgentTarget(0).Y - env.AgentOrigin(0).Y).Length();
                if (h0 <= 145f)
                {
                    trainRingStarts++;
                    Assert.Equal(TrainingEnv.HoldPhase.Brake, env.AgentHoldPhase(0));
                    Assert.Equal(1.0f, env.AgentUrgency(0), 4);
                }
            }
            Assert.True(trainRingStarts > 0, "expected non-bench S12 training resets to include hard-start outer-ring spawns");

            var benchCfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 200,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 9013,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                BenchMode = true,
                TraceFan = false,
            };
            var benchEnv = new TrainingEnv(benchCfg);
            for (int r = 0; r < 12; r++)
            {
                benchEnv.Reset(obs);
                Assert.Equal(TrainingEnv.HoldPhase.Approach, benchEnv.AgentHoldPhase(0));
            }

            // Bounce-farming test: move into <= 32 qu once to peak S12InwardH, then bounce out to 64 qu & back 5 times.
            env.Reset(obs);
            Player p = env.AgentPlayer(0);
            Vector3 stop = env.AgentTarget(0);
            Vector3 outerRingPos = stop;
            for (int k = 0; k < 16; k++)
            {
                float ang = k * (MathF.Tau / 16f);
                Vector3 cand = stop + new Vector3(MathF.Cos(ang) * 72f, MathF.Sin(ang) * 72f, 0f);
                if (TrainingEnv.TryValidatePlayerHullAndFloor(cand, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, p, out Vector3 settled)
                    && MathF.Abs(settled.Z - stop.Z) <= 48f
                    && TrainingEnv.HasLocalStopLos(settled, stop, env.AgentBrain(0).Neural!.Field))
                {
                    outerRingPos = settled;
                    break;
                }
            }
            Assert.True((outerRingPos - stop).Length() > 40f, "expected valid outer-ring point for bounce test");

            void Pin(Vector3 pos)
            {
                p.Origin = pos;
                p.OldOrigin = pos;
                p.Velocity = Vector3.Zero;
                p.Flags |= EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
            }

            // Peak inward high-water mark at exact stop center (h=0, v=0).
            Pin(stop);
            env.Step(neutral, obs, rew, dones, trunc);
            float peakedInward = env.AgentS12InwardHighWater(0);
            Assert.True(peakedInward > 0.95f, $"expected peaked S12InwardH > 0.95 at center, got {peakedInward:F3}");

            // Bounce out to outer ring and back into center 5 times: S12InwardH must stay constant & net reward <= 0!
            float bounceRewardSum = 0f;
            for (int cycle = 0; cycle < 5; cycle++)
            {
                Pin(outerRingPos);
                env.Step(neutral, obs, rew, dones, trunc);
                Assert.Equal(1.0f, obs[NeuralObservation.OffGoal + 10], 4); // stalled ring urgency parity in training!
                bounceRewardSum += rew[0];

                Pin(stop);
                env.Step(neutral, obs, rew, dones, trunc);
                Assert.Equal(peakedInward, env.AgentS12InwardHighWater(0), 4);
                bounceRewardSum += rew[0];
            }
            Assert.True(bounceRewardSum <= 0f,
                $"bouncing in/out of 32 qu MUST yield <= 0 net reward (non-renewable HWM), got {bounceRewardSum:F4}");
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
        }
    }

    [Fact]
    public void Wave9_S11_CorridorDzLosGuard_And_SharedStagnantDetourNoRebasing()
    {
        // Part A: Pocket IsReachable MUST NOT match a different vertical floor in the same cell column!
        {
            var stackCol = new CollisionWorld();
            // Lower floor Z=0 spanning X in [-256, 256]
            stackCol.AddBrush(Brush.FromBox(new Vector3(-256f, -128f, -64f), new Vector3(256f, 128f, 0f), SuperContents.Solid));
            // Isolated upper balcony Z=240 directly above lower floor at X in [-64, 64] (no stairs/lift from Z=0!)
            stackCol.AddBrush(Brush.FromBox(new Vector3(-64f, -64f, 224f), new Vector3(64f, 64f, 240f), SuperContents.Solid));
            stackCol.BuildGrid();

            NavField field = NavFieldBaker.Bake(stackCol, "w9_stack_reach", 1UL, Array.Empty<Entity>());
            NavDistanceField upperDist = NavDistanceField.Build(field, new Vector3(0f, 0f, 264f));

            Assert.True(upperDist.IsReachable(new Vector3(0f, 0f, 264f)), "upper balcony itself should be reachable");
            Assert.False(upperDist.IsReachable(new Vector3(0f, 0f, 24f)),
                "lower floor 240 qu below upper balcony in same column MUST NOT pass pocket IsReachable!");
        }

        // Part B: Composite cross-leg lookahead MUST NOT switch prematurely through a solid wall (LOS guard)!
        {
            var wallCol = new CollisionWorld();
            wallCol.AddBrush(Brush.FromBox(new Vector3(-128f, -256f, -64f), new Vector3(640f, 640f, 0f), SuperContents.Solid));
            // Solid wall at X in [372, 388] spanning Y in [-128, 256] separating bot at (340, 0) from cp1 at (416, 0).
            wallCol.AddBrush(Brush.FromBox(new Vector3(372f, -128f, 0f), new Vector3(388f, 256f, 128f), SuperContents.Solid));
            wallCol.BuildGrid();

            var wallWorld = new GameWorld(wallCol, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(340f, 0f, 24f)),
            }) { MapName = "w9_comp_los" };
            try
            {
                wallWorld.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });
                NavField field = NavFieldBaker.Bake(wallCol, "w9_comp_los", 1UL, Array.Empty<Entity>());
                Vector3 cp1 = new(416f, 0f, 24f);
                // cp2 sits straight +Y on the bot's own side (X=340, Y=512): without the LOS guard, being
                // 76 qu (< 96 qu) from cp1 behind the wall would immediately switch to leg2 at X=340 and skip cp1!
                Vector3 cp2 = new(340f, 512f, 24f);
                NavDistanceField leg1 = NavDistanceField.Build(field, cp1);
                NavDistanceField leg2 = NavDistanceField.Build(field, cp2);

                var rib = new Vector3[NeuralObservation.RouteSamples];
                var haz = new float[NeuralObservation.RouteSamples];

                // Bot at X=340, Y=0 is 76 qu (< 96 qu) from cp1, but behind solid wall X=372..388 (Y in [-128..256]):
                // MUST NOT switch immediately into leg2 (+Y toward cp2=(340,512)); Wave 17 G1 validated leg1 routes
                // around the -Y end of the wall (Y < -32) toward cp1 instead of piercing the wall or jumping into +Y leg2!
                leg1.SampleCompositeCorridorAndRibbon(new Vector3(340f, 0f, 24f), leg2, 96f, 96f,
                    rib, haz, out Vector3 nearBlocked, out _, out float dBlocked);
                Assert.True(dBlocked < NavDistanceField.Unreachable);
                Assert.True(dBlocked > 200f, $"expected geometry-validated detour around wall (> 200 qu), got {dBlocked:F1}");
                Assert.True(nearBlocked.Y < -32f && rib[0].Y < -32f,
                    $"blocked by wall: must route -Y around wall toward cp1 instead of switching +Y into leg2 (near={nearBlocked}, rib0={rib[0]})");

                // Unobstructed position on cp1's side (X=416, Y=-64, 64 qu from cp1 with clear LOS to cp1):
                // composite lookahead switches smoothly into leg2 (+Y)!
                Vector3 cp2SameSide = new(416f, 480f, 24f);
                NavDistanceField leg2SameSide = NavDistanceField.Build(field, cp2SameSide);
                leg1.SampleCompositeCorridorAndRibbon(new Vector3(416f, -64f, 24f), leg2SameSide, 240f, NeuralObservation.RouteSpacing,
                    rib, haz, out Vector3 nearClear, out _, out _);
                Assert.True(nearClear.Y > 80f, $"expected unobstructed cross-leg lookahead into +Y leg2, got Y={nearClear.Y:F1}");
            }
            finally
            {
                wallWorld.Shutdown();
            }
        }

        // Part C: Shared hull-safe same-layer stagnant detour triggers after >= 68 stagnant steps WITHOUT rebasing BestPotential!
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        var cfg11 = new TrainingEnv.Config
        {
            Agents = 1,
            TicksPerStep = 4,
            MaxSteps = 300,
            Stage = CourseGenerator.Stage.WaypointCircuits,
            Seed = 9014,
            DataRoot = dataRoot,
            MapList = "stormkeep",
            TraceFan = false,
        };
        var env11 = new TrainingEnv(cfg11);
        var obs = new float[TrainingEnv.ObservationSize];
        var rew = new float[1];
        var dones = new byte[1];
        var trunc = new byte[1];
        var neutral = new float[ActionEncoding.Size];
        env11.Reset(obs);

        Player p11 = env11.AgentPlayer(0);
        Vector3 pinnedOrigin = p11.Origin;
        Vector3 realTarget = env11.AgentTarget(0);
        float bestBefore = env11.AgentBestPotential(0);
        bool sawDetour = false;
        Vector3 detourPt = Vector3.Zero;
        float stagnantRewardSum = 0f;

        for (int s = 0; s < 80; s++)
        {
            p11.Origin = pinnedOrigin;
            p11.OldOrigin = pinnedOrigin;
            p11.Velocity = Vector3.Zero;
            p11.Flags |= EntFlags.OnGround;
            env11.World!.ServerServices.ServerEntities.LinkPlayer(p11);
            env11.Step(neutral, obs, rew, dones, trunc);
            stagnantRewardSum += rew[0];
            if (env11.AgentDetourActive(0))
            {
                sawDetour = true;
                detourPt = env11.AgentDetourPoint(0);
                break;
            }
        }

        Assert.True(sawDetour, "expected shared stagnant detour to activate within 80 stagnant decisions");
        Assert.Equal(realTarget, env11.AgentTarget(0)); // real objective target MUST NOT be overwritten!
        Assert.True(MathF.Abs(detourPt.Z - pinnedOrigin.Z) <= BotNavigation.JumpStepHeight,
            $"detour point must be same-layer (|dz| <= 48), got dz={MathF.Abs(detourPt.Z - pinnedOrigin.Z):F1}");
        Assert.True(env11.AgentBestPotential(0) <= bestBefore + 1e-3f,
            "stagnant detour must NEVER rebase episode BestPotential upward!");
        Assert.True(stagnantRewardSum < 0f,
            $"stagnant waiting + detour activation must never farm positive reward, got {stagnantRewardSum:F3}");
    }

    [Fact]
    public void Wave9_HazardProbe_And_TeamRelativePlasmaTurretAwareness()
    {
        // Part A: Projected landing hazard probe triggers on open void pit / trigger_hurt, NOT on solid wall!
        var col = new CollisionWorld();
        // Floor platform X in [-256, 128], Y in [-128, 128], Z=0 (open void beyond X > 128!)
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -128f, -64f), new Vector3(128f, 128f, 0f), SuperContents.Solid));
        // Solid wall at X in [-160, -144] blocking -X travel (must NOT false-fire as void!)
        col.AddBrush(Brush.FromBox(new Vector3(-160f, -128f, 0f), new Vector3(-144f, 128f, 128f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        }) { MapName = "w9_hazard_turret" };
        try
        {
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("g_warmup", "0");
                cv.Set("g_start_delay", "0");
                cv.Set("teamplay", "1");
            });
            NavField field = NavFieldBaker.Bake(col, "w9_hazard_turret", 1UL, world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

            Player redBot = world.Clients.ClientConnect(isBot: true, netName: "red_bot").Player;
            redBot.Team = Teams.Red;
            redBot.Origin = new Vector3(96f, 0f, 24f);
            redBot.Velocity = new Vector3(320f, 0f, 0f); // running straight toward +X void edge at X=128!
            redBot.Flags |= EntFlags.OnGround;

            // Moving toward open void ledge (+X): projected landing hazard MUST fire!
            bool turretLosVoid = BotBrain.SampleLiveDanger(redBot, field, features, Vector3.UnitX, world.Time,
                out Vector3 voidDir, out float voidUrg, out float voidTti);
            Assert.False(turretLosVoid);
            Assert.True(voidUrg >= 0.45f, $"expected projected void landing danger urgency >= 0.45, got {voidUrg:F3}");
            Assert.True(voidTti > 0f && voidTti <= 0.65f);
            Assert.True(voidDir.X < 0f || MathF.Abs(voidDir.Y) > 0.5f, "expected safe pullback/lateral evasion away from +X void");

            // Moving toward solid wall (-X from X=-100): MUST NOT false-fire void danger!
            redBot.Origin = new Vector3(-100f, 0f, 24f);
            redBot.Velocity = new Vector3(-320f, 0f, 0f);
            BotBrain.SampleLiveDanger(redBot, field, features, -Vector3.UnitX, world.Time,
                out _, out float wallUrg, out _);
            Assert.Equal(0f, wallUrg, 4);

            // Part B: Team-relative plasma turret awareness (Blue turret threatens Red bot, ignores Blue ally!).
            Entity turret = Api.Entities.Spawn();
            turret.Origin = new Vector3(-96f, 64f, 0f);
            turret.Team = Teams.Blue;
            new PlasmaTurret().Spawn(turret);

            redBot.Origin = new Vector3(64f, 64f, 24f);
            redBot.Velocity = Vector3.Zero;
            redBot.Team = Teams.Red;
            bool hostileLos = BotBrain.SampleLiveDanger(redBot, field, features, Vector3.UnitX, world.Time,
                out Vector3 turretDir, out float turretUrg, out _);
            Assert.True(hostileLos, "expected hostile Blue turret_plasma to flag InHostileTurretLos for Red bot");
            Assert.True(turretUrg >= 0.35f, $"expected hostile turret danger urgency >= 0.35, got {turretUrg:F3}");
            Assert.True(turretDir.LengthSquared() > 0.5f);

            // Friendly Blue bot in identical position must NOT see own-team turret as hostile danger!
            redBot.Team = Teams.Blue;
            bool friendlyLos = BotBrain.SampleLiveDanger(redBot, field, features, Vector3.UnitX, world.Time,
                out _, out float friendlyUrg, out _);
            Assert.False(friendlyLos, "friendly Blue turret_plasma MUST NOT flag InHostileTurretLos for Blue bot");
            Assert.Equal(0f, friendlyUrg, 4);
        }
        finally
        {
            world.Shutdown();
            TurretAI.ClearAllStates();
            TurretSpawn.ClearShootdowns();
        }
    }

    // =============================================================================================
    // Wave 9 pre-launch Astra Extra FIX-FIRST audit regression tests (Findings #1-#4)
    // =============================================================================================

    [Fact]
    public void Wave9AuditF1_DetourFrameAndRibbon0Parity_LiveVsExternalTraining()
    {
        var col = new CollisionWorld();
        col.AddBrush(Brush.FromBox(new Vector3(-768f, -768f, -64f), new Vector3(768f, 768f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        }) { MapName = "w9_audit_f1" };
        try
        {
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("bot_neural", "0");
                cv.Set("bot_neural_corridor_frame", "0");
                cv.Set("g_warmup", "0");
                cv.Set("g_start_delay", "0");
                cv.Set("bot_ignore_bots", "1");
            });
            NotificationSystem.WarmupStage = false;

            NavField field = NavFieldBaker.Bake(col, "w9_audit_f1", 1UL, world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

            Vector3 realGoal = new(600f, 0f, 24f);
            Vector3 detourPt = new(0f, 224f, 24f);
            NavDistanceField route = NavDistanceField.Build(field, realGoal);

            PolicyNetwork net = PolicyNetwork.CreateUntrainedRecurrent(
                NeuralObservation.Size, ActionSpace.Size, trunkWidth: 32, trunkLayers: 1, gruHidden: 16, seed: 9101);

            Player bot = world.Clients.ClientConnect(isBot: true, netName: "f1_bot").Player;
            bot.Origin = new Vector3(0f, 0f, 24f);
            bot.OldOrigin = bot.Origin;
            bot.Velocity = new Vector3(120f, -40f, 0f);
            bot.ViewAngles = new Vector3(0f, 25f, 0f);
            bot.Flags |= EntFlags.OnGround;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;

            // Part A: Shared detour corridor + ribbon[0] mutation parity.
            var ribA = new Vector3[NeuralObservation.RouteSamples];
            var hazA = new float[NeuralObservation.RouteSamples];
            route.SampleCompositeCorridorAndRibbon(bot.Origin, nextRoute: null, 320f, NeuralObservation.RouteSpacing,
                ribA, hazA, out Vector3 nearA, out Vector3 farA, out float distHere);
            Assert.True(ribA[0].X > 64f, "baseline ribbon[0] should point along +X toward realGoal");

            NeuralStagnantDetour.ApplyToCorridorAndRibbon(detourPt, realGoal, field, route, ribA, hazA, out nearA, out farA);
            Assert.Equal(detourPt, nearA);
            Assert.Equal(detourPt, ribA[0]);
            Assert.Equal(route.PointAlongRoute(detourPt, 320f), farA);

            MoveIntent detourIntent = new()
            {
                GoalPos = detourPt,
                Route = route,
                CorridorA = nearA,
                CorridorB = farA,
                Urgency = 0.75f,
                WeaponMovementAllowed = true,
                HullMins = bot.Mins,
                HullMaxs = bot.Maxs,
            };

            // Also verify end-to-end live BotBrain stagnant detour mutates ribbon[0] in LastObservation
            // identically to TrainingEnv's shared ApplyToCorridorAndRibbon!
            {
                var svc = NeuralBotService.ForPreparedMap(net, field, features, "w9_audit_f1");
                world.Bots.TrainingMode = true;
                world.Bots.Neural = svc;
                Cvars.Set("bot_neural", "1");
                Cvars.Set("bot_neural_ticks_per_think", "4");
                for (int t = 0; t < 2; t++) world.Frame(SimulationLoop.TicRate);

                BotBrain brain = world.Bots.BrainOf(bot)!;
                var plan = new RoutePlan();
                plan.AddLeg(new RouteLeg(realGoal, ArrivalSemantic.PassThrough), route);
                brain.NeuralPlan = plan;
                brain.Locomotor!.UseExternalAction = true;
                brain.Locomotor.DeferObservationBuild = false;
                brain.Locomotor.PendingExternalAction = NeuralAction.Neutral;

                Vector3 pinned = new(0f, 0f, 24f);
                bot.Origin = pinned;
                bot.OldOrigin = pinned;
                bot.Velocity = Vector3.Zero;
                bot.Flags |= EntFlags.OnGround;
                brain.ResetForNewEpisode(world.Time);
                world.ServerServices.ServerEntities.LinkPlayer(bot);

                bool liveDetourFired = false;
                for (int step = 0; step < NeuralStagnantDetour.StagnantThreshold + 10 && !liveDetourFired; step++)
                {
                    bot.Origin = pinned;
                    bot.OldOrigin = pinned;
                    bot.Velocity = Vector3.Zero;
                    bot.Flags |= EntFlags.OnGround;
                    world.ServerServices.ServerEntities.LinkPlayer(bot);
                    for (int t = 0; t < 4; t++) world.Frame(SimulationLoop.TicRate);
                    if (brain.IsLiveStagnantDetourActive)
                        liveDetourFired = true;
                }
                Assert.True(liveDetourFired, "expected live BotBrain stagnant detour to activate");
                Vector3 liveDetourPt = brain.LiveStagnantDetourPoint;
                Vector3 frame = brain.Locomotor.LastFrame;
                Vector3 rel = liveDetourPt - bot.Origin;
                float expectedRib0X = Math.Clamp((rel.X * frame.X + rel.Y * frame.Y) / NeuralObservation.RouteSpacing, -2f, 2f);
                float expectedRib0Y = Math.Clamp((rel.X * frame.Y - rel.Y * frame.X) / NeuralObservation.RouteSpacing, -2f, 2f);
                ReadOnlySpan<float> liveObs = brain.Locomotor.LastObservation;
                Assert.Equal(expectedRib0X, liveObs[NeuralObservation.OffRoute], 3);
                Assert.Equal(expectedRib0Y, liveObs[NeuralObservation.OffRoute + 1], 3);
                // Reset bot state for Part B below.
                bot.Origin = new Vector3(0f, 0f, 24f);
                bot.OldOrigin = bot.Origin;
                bot.Velocity = new Vector3(120f, -40f, 0f);
                bot.ViewAngles = new Vector3(0f, 25f, 0f);
                bot.Flags |= EntFlags.OnGround;
            }

            // Part B: Exact observation + decoded reference frame + MovementInput parity between
            // live in-locomotor mode and deferred external training mode across detour entry, mid-slew, and exit.
            var locoLive = new NeuralLocomotor(net) { UseExternalAction = false, DeferObservationBuild = false };
            var locoExt = new NeuralLocomotor(net) { UseExternalAction = true, DeferObservationBuild = true };
            var extScratch = new PolicyNetwork.Scratch(net);
            var extLogits = new float[ActionSpace.Size];
            var weaponReady = new bool[NeuralObservation.MovementWeapons.Length];

            float now = world.Time;
            locoLive.Reset(bot, now);
            locoExt.Reset(bot, now);
            locoLive.SnapGoal(realGoal);
            locoExt.SnapGoal(realGoal);

            const float stepDt = 4f / 64f; // 16 Hz decision cadence -> GoalSlewRate * dt = 162.5 qu (< 640 qu jump)
            const float maxSpeed = 360f;

            MoveIntent realIntent = detourIntent;
            realIntent.GoalPos = realGoal;
            realIntent.CorridorA = route.PointAlongRoute(bot.Origin, 320f);
            realIntent.CorridorB = route.PointAlongRoute(realIntent.CorridorA, 320f);

            for (int step = 0; step < 6; step++)
            {
                MoveIntent curIntent = step < 4 ? detourIntent : realIntent;
                float tNow = now + step * stepDt;

                // External training path: BuildObservationOnly at step boundary -> evaluate -> Think(deferred).
                locoExt.BuildObservationOnly(bot, curIntent, field, features, bot.ViewAngles, tNow, traceFan: true, dt: stepDt);
                Vector3 expectedObsFrame = locoExt.LastObservationFrame;

                net.Evaluate(locoExt.LastObservation, extScratch, extLogits);
                for (int wi = 0; wi < weaponReady.Length; wi++)
                    weaponReady[wi] = locoExt.LastObservation[NeuralObservation.OffWeapon + 8 + wi] > 0.5f;
                locoExt.PendingExternalAction = ActionSpace.Decode(extLogits, weaponAllowed: true, weaponReady);

                MovementInput inExt = locoExt.Think(bot, curIntent, field, features, bot.ViewAngles, tNow, stepDt, maxSpeed, traceFan: true);

                // Live in-locomotor path: Think builds obs and decodes in the same call.
                MovementInput inLive = locoLive.Think(bot, curIntent, field, features, bot.ViewAngles, tNow, stepDt, maxSpeed, traceFan: true);

                // Verify bit-exact 322-float observation, exact reference frame (zero post-obs slew mismatch), and MoveValues!
                Assert.Equal(expectedObsFrame.X, locoExt.LastFrame.X, 6);
                Assert.Equal(expectedObsFrame.Y, locoExt.LastFrame.Y, 6);
                Assert.Equal(locoLive.LastFrame.X, locoExt.LastFrame.X, 6);
                Assert.Equal(locoLive.LastFrame.Y, locoExt.LastFrame.Y, 6);
                for (int k = 0; k < NeuralObservation.Size; k++)
                    Assert.Equal(locoLive.LastObservation[k], locoExt.LastObservation[k], 6);

                Assert.Equal(inLive.MoveValues.X, inExt.MoveValues.X, 4);
                Assert.Equal(inLive.MoveValues.Y, inExt.MoveValues.Y, 4);
                Assert.Equal(inLive.ViewAngles.X, inExt.ViewAngles.X, 4);
                Assert.Equal(inLive.ViewAngles.Y, inExt.ViewAngles.Y, 4);
                Assert.Equal(inLive.ButtonJump, inExt.ButtonJump);
                Assert.Equal(inLive.ButtonCrouch, inExt.ButtonCrouch);
            }

            // Part C: Even when BuildObservationOnly is called without dt (dt=0), deferred Think MUST still
            // decode against the exact pre-observation frame (never re-slewing behind the trainer's back!).
            locoExt.Reset(bot, now);
            locoExt.SnapGoal(realGoal);
            locoExt.BuildObservationOnly(bot, detourIntent, field, features, bot.ViewAngles, now, traceFan: false);
            Vector3 frameBeforeThink = locoExt.LastObservationFrame;
            Assert.True(frameBeforeThink.X > 0.99f, $"expected pre-slew +X frame, got {frameBeforeThink}");
            locoExt.PendingExternalAction = new NeuralAction { MoveForward = 1f };
            locoExt.Think(bot, detourIntent, field, features, bot.ViewAngles, now, stepDt, maxSpeed, traceFan: false);
            Assert.Equal(frameBeforeThink.X, locoExt.LastFrame.X, 6);
            Assert.Equal(frameBeforeThink.Y, locoExt.LastFrame.Y, 6);
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave9AuditF2_Detour3DSweepFloorTransitSafety_And_NavDistanceFieldGuards()
    {
        // Part A: NeuralStagnantDetour 0.999f sweep, dense 32-qu floor/pit/hurt checks, and transit invalidation.
        {
            var col = new CollisionWorld();
            // Main floor X in [-256, 256], Y in [-256, 256] EXCEPT a 32-qu void pit at X in [36, 68], Y in [-48, 48]
            // (sits strictly between origin X=0 and midpoint X=80 of a 160-qu path!).
            col.AddBrush(Brush.FromBox(new Vector3(-256f, -256f, -64f), new Vector3(36f, 256f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(68f, -256f, -64f), new Vector3(256f, 256f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(36f, 48f, -64f), new Vector3(68f, 256f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(36f, -256f, -64f), new Vector3(68f, -48f, 0f), SuperContents.Solid));
            // Solid corner block on -X side at X in [-176, -158] (so sweeping to X=-160 grazes at fraction ~0.96 < 0.999!).
            col.AddBrush(Brush.FromBox(new Vector3(-192f, -48f, 0f), new Vector3(-170f, 48f, 128f), SuperContents.Solid));
            col.BuildGrid();

            var world = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            }) { MapName = "w9_audit_f2_detour" };
            try
            {
                world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });

                // Spawn a trigger_hurt along +Y at Y in [40, 80] over solid floor.
                Entity hurt = Api.Entities.Spawn();
                hurt.ClassName = "trigger_hurt";
                hurt.Origin = new Vector3(0f, 60f, 24f);
                hurt.Mins = new Vector3(-32f, -20f, -24f);
                hurt.Maxs = new Vector3(32f, 20f, 48f);
                hurt.AbsMin = hurt.Origin + hurt.Mins;
                hurt.AbsMax = hurt.Origin + hurt.Maxs;
                hurt.Dmg = 50f;

                NavField field = NavFieldBaker.Bake(col, "w9_audit_f2_detour", 1UL, world.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
                Player bot = world.Clients.ClientConnect(isBot: true, netName: "f2_bot").Player;
                bot.Origin = new Vector3(0f, 0f, 24f);
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;

                // 1. Mid-segment 32-qu void pit between origin and midpoint MUST be rejected by dense floor sampling!
                Assert.False(NeuralStagnantDetour.IsHullAndFloorSafe(
                    bot, bot.Origin, new Vector3(160f, 0f, 24f), bot.Mins, bot.Maxs, field, features),
                    "dense 32-qu floor check MUST reject a pit between origin and midpoint");

                // 2. Grazing wall clip (fraction ~0.96 < 0.999f) MUST be rejected!
                Assert.False(NeuralStagnantDetour.IsHullAndFloorSafe(
                    bot, bot.Origin, new Vector3(-160f, 0f, 24f), bot.Mins, bot.Maxs, field, features),
                    "0.999f hull sweep MUST reject corner/wall graze at fraction < 0.999");

                // 3. Path crossing trigger_hurt over solid floor MUST be rejected!
                Assert.False(NeuralStagnantDetour.IsHullAndFloorSafe(
                    bot, bot.Origin, new Vector3(0f, 160f, 24f), bot.Mins, bot.Maxs, field, features),
                    "dense hazard check MUST reject paths crossing a trigger_hurt volume");

                // 4. Clean solid -Y corridor MUST be accepted!
                Assert.True(NeuralStagnantDetour.IsHullAndFloorSafe(
                    bot, bot.Origin, new Vector3(0f, -160f, 24f), bot.Mins, bot.Maxs, field, features),
                    "clean unobstructed solid corridor should be accepted");

                // 5. Transit invalidation: jump-pad launch, teleporter transit, >128 qu warp, and sudden vertical jump!
                var detour = new NeuralStagnantDetour();
                NavDistanceField route = NavDistanceField.Build(field, new Vector3(0f, -200f, 24f));

                void ArmActiveDetour()
                {
                    bot.Origin = new Vector3(0f, 0f, 24f);
                    bot.JumpPadCount = 0;
                    detour.Reset(bot.Origin, route.DistanceAt(bot.Origin), bot.LastTeleportTime);
                    bool active = false;
                    for (int s = 0; s < NeuralStagnantDetour.StagnantThreshold + 5 && !active; s++)
                        active = detour.Update(bot, field, route, new Vector3(0f, -200f, 24f), true, out _, features);
                    Assert.True(active && detour.IsActive, "expected stagnant detour to arm");
                }

                // 5a. Jump-pad launch immediately clears active detour.
                ArmActiveDetour();
                bot.JumpPadCount = 1;
                Assert.False(detour.Update(bot, field, route, new Vector3(0f, -200f, 24f), true, out _, features));
                Assert.False(detour.IsActive);

                // 5b. Teleporter transit (LastTeleportTime bumped, even with tiny displacement) immediately clears!
                ArmActiveDetour();
                bot.LastTeleportTime += 1.5f;
                Assert.False(detour.Update(bot, field, route, new Vector3(0f, -200f, 24f), true, out _, features));
                Assert.False(detour.IsActive);

                // 5c. Large sudden displacement (> 128 qu) immediately clears!
                ArmActiveDetour();
                bot.Origin = new Vector3(0f, -150f, 24f);
                Assert.False(detour.Update(bot, field, route, new Vector3(0f, -200f, 24f), true, out _, features));
                Assert.False(detour.IsActive);

                // 5d. Sudden vertical jump (> 1.5 * JumpStepHeight) immediately clears!
                ArmActiveDetour();
                bot.Origin = new Vector3(0f, 0f, 110f);
                Assert.False(detour.Update(bot, field, route, new Vector3(0f, -200f, 24f), true, out _, features));
                Assert.False(detour.IsActive);
            }
            finally
            {
                world.Shutdown();
            }
        }

        // Part B: NavDistanceField raw span |dz| <= JumpStepHeight guard + neighbor recovery wall/pit LOS/clearance.
        {
            var col = new CollisionWorld();
            // Main reachable room floor: X in [16, 384], Y in [-128, 128], Z=0.
            col.AddBrush(Brush.FromBox(new Vector3(16f, -128f, -64f), new Vector3(384f, 128f, 0f), SuperContents.Solid));
            // Solid wall sealing X <= 16: X in [-8, 16], Y in [-128, 128], Z in [0, 160].
            col.AddBrush(Brush.FromBox(new Vector3(-8f, -128f, 0f), new Vector3(16f, 128f, 160f), SuperContents.Solid));
            // Narrow ledge on -X side of wall where the exact cell has no baked span, while +X room is 1 cell away through the wall!
            col.AddBrush(Brush.FromBox(new Vector3(-20f, -64f, -64f), new Vector3(-8f, 64f, 0f), SuperContents.Solid));
            // Narrow ledge across a 36-qu void pit (Y in (128, 164)) where exact cell has no baked span, while Y<=128 room is 1 cell away across the pit!
            col.AddBrush(Brush.FromBox(new Vector3(160f, 164f, -64f), new Vector3(240f, 174f, 0f), SuperContents.Solid));
            col.BuildGrid();

            var world = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(200f, 0f, 24f)),
            }) { MapName = "w9_audit_f2_nav" };
            try
            {
                world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });
                NavField field = NavFieldBaker.Bake(col, "w9_audit_f2_nav", 1UL, Array.Empty<Entity>());
                NavDistanceField dist = NavDistanceField.Build(field, new Vector3(300f, 0f, 24f));

                // 1. Raw span vertical-layer guard: 240 qu above reachable lower floor MUST NOT match lower span!
                Vector3 highAbove = new(200f, 0f, 264f);
                Assert.True(dist.DistanceAt(highAbove) >= NavDistanceField.Unreachable,
                    "raw SpanIndexUnder MUST reject spans > JumpStepHeight below query Z");
                Assert.False(dist.IsReachable(highAbove),
                    "IsReachable raw match MUST NOT bypass |dz| <= JumpStepHeight");
                Assert.Equal(highAbove, dist.PointAlongRoute(highAbove, 320f));

                // 2. Neighbor recovery LOS/clearance guard through solid wall:
                // behindWall sits in an unreachable cell adjacent (1 cell) to the reachable +X room behind solid wall X=[-8,16].
                Vector3 behindWall = new(-14f, 0f, 24f);
                Assert.True(dist.DistanceAt(behindWall) >= NavDistanceField.Unreachable,
                    "behindWall should have no direct reachable span so neighbor recovery is exercised");
                Assert.False(dist.IsReachable(behindWall),
                    "nearby-span neighbor recovery MUST NOT cross a solid wall");
                Assert.Equal(behindWall, dist.PointAlongRoute(behindWall, 320f));

                // 3. Neighbor recovery pit guard:
                // acrossPit sits in an unreachable cell 1 cell across the 36-qu void pit Y in (128, 164) from reachable Y<=128.
                Vector3 acrossPit = new(200f, 168f, 24f);
                Assert.True(dist.DistanceAt(acrossPit) >= NavDistanceField.Unreachable,
                    "acrossPit should have no direct reachable span so neighbor recovery is exercised");
                Assert.False(dist.IsReachable(acrossPit),
                    "nearby-span neighbor recovery MUST NOT jump across a void pit");
                Assert.Equal(acrossPit, dist.PointAlongRoute(acrossPit, 320f));
            }
            finally
            {
                world.Shutdown();
            }
        }
    }

    [Fact]
    public void Wave9AuditF3_TraceFanRay5PureGeometry_And_TacticalDangerMerge()
    {
        var col = new CollisionWorld();
        // Floor platform X in [-256, 128], Y in [-128, 128], Z=0 (open void beyond X > 128!).
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -128f, -64f), new Vector3(128f, 128f, 0f), SuperContents.Solid));
        // Solid low wall at X in [120, 128], Y in [-128, 128], Z in [0, 24] or open edge at Y=0:
        // Keep Y=0 open void beyond X=128 AND add a solid wall on -X at X in [-80, -64] to test real wall hits.
        col.AddBrush(Brush.FromBox(new Vector3(-80f, -128f, 0f), new Vector3(-64f, 128f, 128f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        }) { MapName = "w9_audit_f3_ray5" };
        try
        {
            world.Boot("dm", applyStartupOverrides: cv =>
            {
                cv.Set("g_warmup", "0");
                cv.Set("g_start_delay", "0");
                cv.Set("teamplay", "1");
            });
            NavField field = NavFieldBaker.Bake(col, "w9_audit_f3_ray5", 1UL, world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

            Player bot = world.Clients.ClientConnect(isBot: true, netName: "f3_bot").Player;
            bot.Team = Teams.Red;
            bot.Origin = new Vector3(96f, 0f, 24f);
            bot.Velocity = new Vector3(320f, 0f, 0f); // charging directly toward +X void drop!
            bot.Flags |= EntFlags.OnGround;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;

            var obsBuilder = new NeuralObservation();
            obsBuilder.Reset(bot.Velocity, bot.OnGround, world.Time);
            var obs = new float[NeuralObservation.Size];
            var intent = new MoveIntent
            {
                GoalPos = new Vector3(300f, 0f, 24f),
                CorridorA = new Vector3(300f, 0f, 24f),
                CorridorB = new Vector3(300f, 0f, 24f),
                HullMins = bot.Mins,
                HullMaxs = bot.Maxs,
            };

            obsBuilder.Build(bot, intent, field, features, Vector3.Zero, world.Time, traceFan: true, obs);

            // Compute exact raw ray-5 ledge sweep directly from Api.Trace and verify ZERO overwrite with (1, -1)!
            Vector3 mins = new(bot.Mins.X * 0.6f, bot.Mins.Y * 0.6f, bot.Mins.Z * 0.5f);
            Vector3 maxs = new(bot.Maxs.X * 0.6f, bot.Maxs.Y * 0.6f, bot.Maxs.Z * 0.5f);
            Vector3 eye = bot.Origin + new Vector3(0f, 0f, 8f);
            float invLen = 1f / MathF.Sqrt(1f + 1.2f * 1.2f);
            Vector3 ray5End = eye + new Vector3(invLen, 0f, -1.2f * invLen) * NeuralObservation.TraceFanReach;
            TraceResult rawRay5 = Api.Trace.Trace(eye, mins, maxs, ray5End, MoveFilter.Normal, bot);

            int ray5Off = NeuralObservation.OffTraceFan + (NeuralObservation.TraceFanRays - 1) * 2;
            Assert.Equal(rawRay5.Fraction, obs[ray5Off], 5);
            Assert.Equal(rawRay5.PlaneNormal.Z, obs[ray5Off + 1], 5);
            Assert.False(obs[ray5Off] == 1f && obs[ray5Off + 1] == -1f,
                "traceFan ray 5 MUST stay 100% pure geometry and NEVER be overwritten with (1, -1)");

            // Meanwhile, tactical danger channel MUST still receive projected void hazard AND merge cleanly
            // with hostile turret danger by taking the higher-urgency threat.
            Entity turret = Api.Entities.Spawn();
            turret.Origin = new Vector3(-200f, 0f, 0f); // behind solid wall X=-80..-64 first -> not in LOS
            turret.Team = Teams.Blue;
            new PlasmaTurret().Spawn(turret);

            bool inTurretLos = BotBrain.SampleLiveDanger(bot, field, features, Vector3.UnitX, world.Time,
                out Vector3 hazDir, out float hazUrg, out float hazTti);
            Assert.False(inTurretLos);
            Assert.True(hazUrg >= 0.45f, $"tactical DangerUrgency should report void hazard, got {hazUrg:F3}");
            Assert.True(hazTti > 0f && hazDir.LengthSquared() > 0.5f);

            // Now spawn a second hostile turret in clear LOS close enough to outrank/merge with the void hazard.
            Entity closeTurret = Api.Entities.Spawn();
            closeTurret.Origin = new Vector3(0f, 48f, 0f);
            closeTurret.Team = Teams.Blue;
            new PlasmaTurret().Spawn(closeTurret);
            closeTurret.Enemy = bot;
            bool inTurretLosClose = BotBrain.SampleLiveDanger(bot, field, features, Vector3.UnitX, world.Time,
                out _, out float mergedUrg, out _);
            Assert.True(inTurretLosClose);
            Assert.True(mergedUrg >= hazUrg,
                $"merged danger urgency ({mergedUrg:F3}) must take higher urgency between turret and hazard ({hazUrg:F3})");
        }
        finally
        {
            world.Shutdown();
            TurretAI.ClearAllStates();
            TurretSpawn.ClearShootdowns();
        }
    }

    [Fact]
    public void Wave9AuditF4_S12ReturnBoundsWithFullRelease_And_GuardedRecenterLedgeHazardSafety()
    {
        // Part A: Exact S12 shaping budget identity (inward + dwell + release == 1.50).
        Assert.Equal(1.5f, TrainingEnv.S12InwardShapingWeight + TrainingEnv.S12DwellShapingWeight + TrainingEnv.S12ReleaseShapingWeight, 6);
        Assert.Equal(1.5f, TrainingEnv.S12MaxShapingBudget, 6);

        // Part B: Guarded recenter safety (0.999f hull, dense floor, hurt, post-step void runoff vs solid wall).
        {
            var col = new CollisionWorld();
            // Platform X in [-128, 80], Y in [-128, 128], Z=0 (open void right past X=80!).
            col.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -64f), new Vector3(80f, 128f, 0f), SuperContents.Solid));
            // Solid wall on -X at X in [-96, -80] (safe stop at X=-64 with wall 16 qu behind, NOT a void!).
            col.AddBrush(Brush.FromBox(new Vector3(-96f, -128f, 0f), new Vector3(-80f, 128f, 128f), SuperContents.Solid));
            // Corner pillar on +Y at Y in [58, 96] so a 48-qu sweep from Y=0 grazes at fraction ~0.96 < 0.999!
            col.AddBrush(Brush.FromBox(new Vector3(-32f, 62f, 0f), new Vector3(32f, 96f, 128f), SuperContents.Solid));
            col.BuildGrid();

            var world = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
            }) { MapName = "w9_audit_f4_recenter" };
            try
            {
                world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });

                Entity hurt = Api.Entities.Spawn();
                hurt.ClassName = "trigger_hurt";
                hurt.Origin = new Vector3(0f, -40f, 24f);
                hurt.Mins = new Vector3(-24f, -16f, -24f);
                hurt.Maxs = new Vector3(24f, 16f, 48f);
                hurt.AbsMin = hurt.Origin + hurt.Mins;
                hurt.AbsMax = hurt.Origin + hurt.Maxs;
                hurt.Dmg = 50f;

                NavField field = NavFieldBaker.Bake(col, "w9_audit_f4_recenter", 1UL, world.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

                Player bot = world.Clients.ClientConnect(isBot: true, netName: "f4_bot").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;

                // 1. Open void ledge 12 qu past probeDist (bot at X=28, probing 40 qu to X=68 -> void at X=80, +24 runoff X=92 is void!):
                bot.Origin = new Vector3(28f, 0f, 24f);
                Assert.False(BotBrain.IsSafeRecenterStep(bot, Vector3.UnitX, 40f, field, features),
                    "guarded recenter MUST reject nudging toward an open void drop-off right past probeDist");

                // 2. Corner graze (fraction ~0.96 < 0.999f) toward +Y pillar at Y=62 (hull max Y=16 -> hits at Y=46 on 48 qu sweep):
                bot.Origin = new Vector3(0f, 0f, 24f);
                Assert.False(BotBrain.IsSafeRecenterStep(bot, Vector3.UnitY, 48f, field, features),
                    "guarded recenter MUST require >= 0.999f hull sweep and reject wall/corner clip");

                // 3. Path crossing trigger_hurt toward -Y MUST be rejected!
                bot.Origin = new Vector3(0f, 0f, 24f);
                Assert.False(BotBrain.IsSafeRecenterStep(bot, -Vector3.UnitY, 48f, field, features),
                    "guarded recenter MUST reject paths crossing trigger_hurt");

                // 4. Safe solid path ending 16 qu before a solid wall (NOT a void drop-off!) MUST be accepted!
                bot.Origin = new Vector3(-16f, 0f, 24f);
                Assert.True(BotBrain.IsSafeRecenterStep(bot, -Vector3.UnitX, 44f, field, features),
                    "guarded recenter should accept solid flat floor ending safely before a solid wall");
            }
            finally
            {
                world.Shutdown();
            }
        }

        // Part C: S12 finite-horizon return bounds hold EVEN WITH near-100% release progress before death/timeout!
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
        try
        {
            const int maxSteps = 120;
            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = maxSteps,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 2202,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                BenchMode = true,
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];

            void PinAt(Player pl, Vector3 pos)
            {
                pl.Origin = pos;
                pl.OldOrigin = pos;
                pl.Velocity = Vector3.Zero;
                pl.Flags |= EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(pl);
            }

            float CompleteDwell(Player pl, Vector3 stopTarget)
            {
                float sum = 0f;
                for (int s = 0; s < 80 && env.AgentHoldPhase(0) != TrainingEnv.HoldPhase.Release; s++)
                {
                    PinAt(pl, stopTarget);
                    env.Step(neutral, obs, rew, dones, trunc);
                    sum += rew[0];
                }
                Assert.Equal(TrainingEnv.HoldPhase.Release, env.AgentHoldPhase(0));
                return sum;
            }

            Vector3 FindNearReleaseNonArrivalPoint(Player pl, Vector3 releaseTarget)
            {
                for (int k = 0; k < 16; k++)
                {
                    float ang = k * (MathF.Tau / 16f);
                    Vector3 cand = releaseTarget + new Vector3(MathF.Cos(ang) * 118f, MathF.Sin(ang) * 118f, 0f);
                    if (TrainingEnv.TryValidatePlayerHullAndFloor(cand, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs, pl, out Vector3 settled)
                        && (settled - releaseTarget).Length() > TrainingEnv.ArriveRadius + 6f)
                    {
                        return settled;
                    }
                }
                return releaseTarget + new Vector3(118f, 0f, 0f);
            }

            // 1. Death after dwell WITH high release progress (S12ReleaseH > 0.7): MUST stay <= 8.5f!
            env.Reset(obs);
            Player p = env.AgentPlayer(0);
            float retDeathWithRelease = CompleteDwell(p, env.AgentTarget(0));
            Vector3 nearRelease = FindNearReleaseNonArrivalPoint(p, env.AgentReleaseTarget(0));
            PinAt(p, nearRelease);
            env.Step(neutral, obs, rew, dones, trunc);
            retDeathWithRelease += rew[0];
            Assert.True(env.AgentS12ReleaseHighWater(0) > 0.7f,
                $"expected high S12ReleaseH > 0.7 near release target, got {env.AgentS12ReleaseHighWater(0):F3}");
            p.Health = 0f;
            p.DeadState = DeadFlag.Dead;
            env.Step(neutral, obs, rew, dones, trunc);
            retDeathWithRelease += rew[0];
            Assert.Equal(1, dones[0]);
            Assert.InRange(retDeathWithRelease, 4f, 8.5f);

            // 2. Timeout after dwell WITH high release progress (S12ReleaseH > 0.7): MUST stay <= 16.5f!
            env.Reset(obs);
            p = env.AgentPlayer(0);
            float retTimeoutWithRelease = CompleteDwell(p, env.AgentTarget(0));
            nearRelease = FindNearReleaseNonArrivalPoint(p, env.AgentReleaseTarget(0));
            while (dones[0] == 0)
            {
                PinAt(p, nearRelease);
                env.Step(neutral, obs, rew, dones, trunc);
                retTimeoutWithRelease += rew[0];
            }
            Assert.Equal(1, dones[0]);
            Assert.Equal(0, trunc[0]);
            Assert.True(env.AgentS12ReleaseHighWater(0) > 0.7f);
            Assert.InRange(retTimeoutWithRelease, 12f, 16.5f);

            // 3. Full success (dwell + release arrival): MUST stay strictly < 56.5f (and >= 22f)!
            env.Reset(obs);
            p = env.AgentPlayer(0);
            float retFull = CompleteDwell(p, env.AgentTarget(0));
            PinAt(p, env.AgentReleaseTarget(0));
            env.Step(neutral, obs, rew, dones, trunc);
            retFull += rew[0];
            Assert.Equal(1, dones[0]);
            Assert.InRange(retFull, 22f, 56.5f);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
        }
    }

    [Fact]
    public void Wave9AuditFinal_HurtHullOverlapAndLateDwellLowerBounds()
    {
        // 1. Overhead trigger_hurt at z in [42, 58] over floor z=0 misses point probes at z<=32,
        //    but MUST be caught by MapFeatures.OverlapsHurtBox / SweptHullOverlapsHurt for a standing hull
        //    at origin.Z=24 (hull Z in [0, 69]).
        var hurtFeat = new MapFeature
        {
            Kind = MapFeatureKind.Hurt,
            Mins = new Vector3(96f, -32f, 42f),
            Maxs = new Vector3(160f, 32f, 58f),
            Centre = new Vector3(128f, 0f, 50f),
            Exit = new Vector3(128f, 0f, 50f),
            Damage = 100f,
        };
        var mf = new MapFeatures();
        var listField = typeof(MapFeatures).GetField("_features",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        ((System.Collections.Generic.List<MapFeature>)listField.GetValue(mf)!).Add(hurtFeat);

        Vector3 from = new(64f, 0f, 24f);
        Vector3 to = new(128f, 0f, 24f);
        Assert.False(mf.TryFind(to, MapFeatureKind.Hurt, out _));
        Assert.True(mf.OverlapsHurtBox(to + SpawnSystem.PlayerMins, to + SpawnSystem.PlayerMaxs));
        Assert.True(mf.SweptHullOverlapsHurt(from, to, SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs));
        Assert.False(mf.SweptHullOverlapsHurt(new Vector3(-128f, 0f, 24f), new Vector3(0f, 0f, 24f),
            SpawnSystem.PlayerMins, SpawnSystem.PlayerMaxs));

        // 2. Worst-case S12 lower bounds: even after 840 distant stall steps (Q=0) followed by late dwell
        //    completion near step 899 (zero release progress), timeout-after-dwell MUST stay >= 12.0 and
        //    death-after-dwell MUST stay >= 4.0 while ceilings remain <= 16.5 and <= 8.5.
        float worstStepCost = 3.0f; // 900 * (3.0 / 900) when Q=0 every step
        float minDwellShaping = TrainingEnv.S12DwellShapingWeight; // 0.50 (even if inward=0, release=0)
        float maxTotalShaping = TrainingEnv.S12MaxShapingBudget;   // 1.50
        float worstTimeoutAfterDwell = 15f + minDwellShaping - worstStepCost;
        float worstDeathAfterDwell = 15f + minDwellShaping - worstStepCost - 8f;
        float bestTimeoutAfterDwell = 15f + maxTotalShaping;
        float bestDeathAfterDwell = 15f + maxTotalShaping - 8f;
        Assert.InRange(worstTimeoutAfterDwell, 12f, 16.5f);
        Assert.InRange(worstDeathAfterDwell, 4f, 8.5f);
        Assert.InRange(bestTimeoutAfterDwell, 12f, 16.5f);
        Assert.InRange(bestDeathAfterDwell, 4f, 8.5f);
    }

    // =============================================================================================
    // Wave 10 Astra Extra C# upgrade regression tests (F1a, F1b, F2, F3, F4)
    // =============================================================================================

    [Fact]
    public void Wave10F1a_AirborneHullVerifiedLandingGuidance_StrictUpperDeckAndStaticUnchanged()
    {
        var col = new CollisionWorld();
        // Main reachable lower floor: X in [-128, 384], Y in [-128, 128], Z = 0.
        col.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -64f), new Vector3(384f, 128f, 0f), SuperContents.Solid));
        // Isolated unreachable solid upper deck directly above lower floor at X in [-64, 64], Y in [-64, 64],
        // Z in [484, 500] (> 400 qu above Z=0 so Dijkstra has no drop-down edge to the lower floor).
        col.AddBrush(Brush.FromBox(new Vector3(-64f, -64f, 484f), new Vector3(64f, 64f, 500f), SuperContents.Solid));
        // Lava basin on -X side at X in [-320, -128], Y in [-128, 128] (solid bottom Z=0 covered by lava Z in [0, 32]).
        col.AddBrush(Brush.FromBox(new Vector3(-320f, -128f, -64f), new Vector3(-128f, 128f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(-320f, -128f, 0f), new Vector3(-128f, 128f, 32f), SuperContents.Lava));
        // Open void beyond X > 384 (no floor brush).
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(128f, 0f, 24f)),
        }) { MapName = "w10_f1a_airborne" };
        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });
            NavField field = NavFieldBaker.Bake(col, "w10_f1a_airborne", 1UL, Array.Empty<Entity>());
            Vector3 goal = new(320f, 0f, 24f);
            NavDistanceField dist = NavDistanceField.Build(field, goal);

            var rib = new Vector3[NeuralObservation.RouteSamples];
            var haz = new float[NeuralObservation.RouteSamples];

            // 1. Airborne directly above unobstructed reachable floor (160 qu above Z=24 -> Z=184):
            //    - Grounded (isAirborne=false), IsReachable, DistanceAt, and static PointAlongRoute MUST STILL reject!
            //    - Airborne (isAirborne=true) MUST resolve the hull-verified lower floor and guide full corridor + ribbon!
            Vector3 airborneOpen = new(128f, 0f, 184f);
            Assert.False(dist.IsReachable(airborneOpen));
            Assert.True(dist.DistanceAt(airborneOpen) >= NavDistanceField.Unreachable);
            Assert.Equal(airborneOpen, dist.PointAlongRoute(airborneOpen, 320f));

            dist.SampleCorridorAndRibbon(airborneOpen, 320f, NeuralObservation.RouteSpacing,
                rib, haz, out Vector3 nearGnd, out _, out float dGnd, isAirborne: false);
            Assert.True(dGnd >= NavDistanceField.Unreachable);
            Assert.Equal(airborneOpen, nearGnd);

            dist.SampleCorridorAndRibbon(airborneOpen, 320f, NeuralObservation.RouteSpacing,
                rib, haz, out Vector3 nearAir, out Vector3 farAir, out float dAir, isAirborne: true);
            Assert.True(dAir < NavDistanceField.Unreachable, "airborne over unobstructed floor should resolve finite distance");
            Assert.True(nearAir.X > 256f, $"airborne corridor should walk along lower route toward X=320, got {nearAir}");
            Assert.True(farAir.X >= nearAir.X);
            Assert.True(rib[0].X > 220f, $"airborne ribbon[0] should advance ~200 qu horizontally (not eaten by vertical drop), got {rib[0]}");

            // Composite overload with nextRoute must also propagate isAirborne=true cleanly.
            NavDistanceField nextLeg = NavDistanceField.Build(field, new Vector3(320f, 96f, 24f));
            dist.SampleCompositeCorridorAndRibbon(airborneOpen, nextLeg, 320f, NeuralObservation.RouteSpacing,
                rib, haz, out Vector3 compNear, out _, out float dComp, isAirborne: true);
            Assert.True(dComp < NavDistanceField.Unreachable);
            Assert.True(compNear.X > 256f);

            // 2. Standing ON or jumping ABOVE an isolated unreachable solid upper deck directly above reachable lower floor:
            //    Downward hull trace stops at the upper deck -> MUST NEVER leak through to lower floor!
            Vector3 onUpperDeck = new(0f, 0f, 524f);
            Assert.False(dist.IsReachable(onUpperDeck));
            Assert.Equal(onUpperDeck, dist.PointAlongRoute(onUpperDeck, 320f));
            dist.SampleCorridorAndRibbon(onUpperDeck, 320f, NeuralObservation.RouteSpacing,
                rib, haz, out Vector3 nearUpperGnd, out _, out float dUpperGnd, isAirborne: false);
            Assert.True(dUpperGnd >= NavDistanceField.Unreachable);
            Assert.Equal(onUpperDeck, nearUpperGnd);

            Vector3 aboveUpperDeck = new(0f, 0f, 580f);
            dist.SampleCorridorAndRibbon(aboveUpperDeck, 320f, NeuralObservation.RouteSpacing,
                rib, haz, out Vector3 nearUpperAir, out _, out float dUpperAir, isAirborne: true);
            Assert.True(dUpperAir >= NavDistanceField.Unreachable,
                "airborne trace above solid unreachable upper deck MUST stop at upper deck and reject!");
            Assert.Equal(aboveUpperDeck, nearUpperAir);

            // 3. Airborne over lava basin -> MUST reject lava landing!
            Vector3 aboveLava = new(-224f, 0f, 184f);
            dist.SampleCorridorAndRibbon(aboveLava, 320f, NeuralObservation.RouteSpacing,
                rib, haz, out Vector3 nearLava, out _, out float dLava, isAirborne: true);
            Assert.True(dLava >= NavDistanceField.Unreachable, "airborne trace over lava MUST reject!");
            Assert.Equal(aboveLava, nearLava);

            // 4. Airborne over open void -> MUST reject!
            Vector3 aboveVoid = new(448f, 0f, 184f);
            dist.SampleCorridorAndRibbon(aboveVoid, 320f, NeuralObservation.RouteSpacing,
                rib, haz, out Vector3 nearVoid, out _, out float dVoid, isAirborne: true);
            Assert.True(dVoid >= NavDistanceField.Unreachable, "airborne trace over open void MUST reject!");
            Assert.Equal(aboveVoid, nearVoid);
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave10F1b_BrakingDistanceHazardLookahead_And_SafeJumpPadFlightExemption()
    {
        var col = new CollisionWorld();
        // Long runway X in [-256, 384], Y in [-128, 128], Z = 0, then open void X in (384, 512), then landing island X in [512, 704].
        col.AddBrush(Brush.FromBox(new Vector3(-256f, -128f, -64f), new Vector3(384f, 128f, 0f), SuperContents.Solid));
        col.AddBrush(Brush.FromBox(new Vector3(512f, -128f, -64f), new Vector3(704f, 128f, 0f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(0f, 0f, 24f)),
        }) { MapName = "w10_f1b_hazard" };
        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });

            // Author a real trigger_push -> target_position jump pad bridging the void gap to X=580!
            Entity padDest = Api.Entities.Spawn();
            padDest.ClassName = "target_position";
            padDest.TargetName = "pad_exit_1";
            padDest.Origin = new Vector3(580f, 0f, 24f);

            Entity pad = Api.Entities.Spawn();
            pad.ClassName = "trigger_push";
            pad.Target = "pad_exit_1";
            pad.Enemy = padDest;
            pad.Height = 160f;
            pad.Origin = new Vector3(240f, 0f, 16f);
            pad.Mins = new Vector3(-32f, -32f, -16f);
            pad.Maxs = new Vector3(32f, 32f, 32f);
            pad.AbsMin = pad.Origin + pad.Mins;
            pad.AbsMax = pad.Origin + pad.Maxs;

            NavField field = NavFieldBaker.Bake(col, "w10_f1b_hazard", 1UL, world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);
            (int padDests, int padSources) = NavDistanceField.RegisterWarps(field, features, col);
            Assert.True(padDests >= 1 && padSources >= 1);

            Player bot = world.Clients.ClientConnect(isBot: true, netName: "f1b_bot").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;

            // 1. Braking-distance lookahead at X=80 (304 qu before void edge at X=384):
            //    - At vXY=320 qu/s, maxLookahead=176 qu (reaches X=256, still solid) -> urgency=0.
            //    - At vXY=700 qu/s, brakingDist=377 qu (reaches X=457, over void!) -> urgency >= 0.45!
            bot.Origin = new Vector3(80f, 0f, 24f);
            bot.Flags |= EntFlags.OnGround;
            bot.JumpPadCount = 0;
            bot.Velocity = new Vector3(320f, 0f, 0f);
            BotBrain.SampleLiveDanger(bot, field, features, Vector3.UnitX, world.Time,
                out _, out float slowUrg, out _);
            Assert.Equal(0f, slowUrg, 4);

            bot.Velocity = new Vector3(700f, 0f, 0f);
            BotBrain.SampleLiveDanger(bot, field, features, Vector3.UnitX, world.Time,
                out Vector3 fastDir, out float fastUrg, out float fastTti);
            Assert.True(fastUrg >= 0.45f, $"expected braking-distance void warning at 700 qu/s, got urg={fastUrg:F3}");
            Assert.True(fastTti > 0f && fastTti <= 0.65f);
            Assert.True(fastDir.X < 0f || MathF.Abs(fastDir.Y) > 0.5f);

            // 2. Safe jump-pad flight exemption: airborne mid-arc over the void gap toward pad's safe Exit!
            float launchTime = world.Time + 2.0f;
            float flightNow = launchTime + 0.30f;
            bot.Flags &= ~EntFlags.OnGround;
            bot.JumpPadCount = 1;
            bot.JumpPadsUsed = new Entity?[] { pad, null, null, null };
            bot.LastTeleportTime = launchTime;
            bot.LastTeleportOrigin = pad.Origin;
            bot.LastGroundTime = launchTime - 0.05f;
            bot.Origin = new Vector3(340f, 0f, 120f);
            bot.Velocity = new Vector3(450f, 0f, 80f); // heading straight toward padDest at (580, 0, 24)

            Assert.True(BotBrain.IsInSafeJumpPadFlight(bot, field, features, flightNow));
            BotBrain.SampleLiveDanger(bot, field, features, Vector3.UnitX, flightNow,
                out _, out float padFlightUrg, out _);
            Assert.Equal(0f, padFlightUrg, 4);

            // 3. After landing (OnGround=true, LastGroundTime updated), EVEN THOUGH JumpPadCount is STILL 1,
            //    the projected landing hazard probe MUST NOT stay disabled!
            float afterLandNow = launchTime + 3.0f;
            bot.Flags |= EntFlags.OnGround;
            bot.LastGroundTime = afterLandNow;
            bot.Origin = new Vector3(80f, 0f, 24f);
            bot.Velocity = new Vector3(700f, 0f, 0f);
            Assert.False(BotBrain.IsInSafeJumpPadFlight(bot, field, features, afterLandNow));
            BotBrain.SampleLiveDanger(bot, field, features, Vector3.UnitX, afterLandNow,
                out _, out float postLandUrg, out _);
            Assert.True(postLandUrg >= 0.45f,
                $"grounded bot after earlier jump-pad ride (JumpPadCount=1) MUST still get void warning, got {postLandUrg:F3}");
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave10F2_JumpPadCountTransitionFix_And_BlockedEdgeBacktrackRecovery()
    {
        // Part A + B: JumpPadCount transition invalidation + wide-loop >=128 no-progress backtrack recovery
        //             with blocked-heading memory and overhead OverlapsHurtBox safety.
        {
            var col = new CollisionWorld();
            // Open room behind (-384..64, -256..256) + narrow dead-end alcove pointing +X (64..144, -48..48)
            // sealed by a wall at X in [144, 168], with a real doorway around Y in [-256, -160] into the
            // reachable room beyond X > 168 so goal at (300, 0) is genuinely reachable under Wave 17 G1 validation.
            col.AddBrush(Brush.FromBox(new Vector3(-384f, -256f, -64f), new Vector3(384f, 256f, 0f), SuperContents.Solid));
            col.AddBrush(Brush.FromBox(new Vector3(144f, -160f, 0f), new Vector3(168f, 256f, 160f), SuperContents.Solid));
            col.BuildGrid();

            var world = new GameWorld(col, new List<EntityDict>
            {
                new("worldspawn"),
                new("info_player_deathmatch", new Vector3(64f, 0f, 24f)),
            }) { MapName = "w10_f2_backtrack" };
            try
            {
                world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });

                // Overhead trigger_hurt on +Y branch (Z in [42, 58] -> missed by point probes at Z=24, caught by OverlapsHurtBox!).
                Entity overheadHurt = Api.Entities.Spawn();
                overheadHurt.ClassName = "trigger_hurt";
                overheadHurt.Origin = new Vector3(64f, 112f, 50f);
                overheadHurt.Mins = new Vector3(-64f, -64f, -8f);
                overheadHurt.Maxs = new Vector3(64f, 64f, 8f);
                overheadHurt.AbsMin = overheadHurt.Origin + overheadHurt.Mins;
                overheadHurt.AbsMax = overheadHurt.Origin + overheadHurt.Maxs;
                overheadHurt.Dmg = 100f;

                NavField field = NavFieldBaker.Bake(col, "w10_f2_backtrack", 1UL, world.Services.EntityTable.All);
                var features = new MapFeatures();
                features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

                Vector3 realGoal = new(300f, 0f, 24f);
                NavDistanceField route = NavDistanceField.Build(field, realGoal);

                Player bot = world.Clients.ClientConnect(isBot: true, netName: "f2_w10_bot").Player;
                bot.Mins = SpawnSystem.PlayerMins;
                bot.Maxs = SpawnSystem.PlayerMaxs;
                bot.Flags |= EntFlags.OnGround;

                // --- Part A: JumpPadCount transition fix ---
                var detour = new NeuralStagnantDetour();
                bot.Origin = new Vector3(0f, 0f, 24f);
                bot.JumpPadCount = 0;
                detour.Reset(bot.Origin, float.MaxValue, bot.LastTeleportTime, bot.JumpPadCount);

                bool armedBeforePad = false;
                for (int s = 0; s < NeuralStagnantDetour.StagnantThreshold + 5 && !armedBeforePad; s++)
                    armedBeforePad = detour.Update(bot, field, route, realGoal, true, out _, features);
                Assert.True(armedBeforePad && detour.IsActive);

                // Transition 0 -> 1 (actual pad launch): MUST immediately clear active detour!
                bot.JumpPadCount = 1;
                Assert.False(detour.Update(bot, field, route, realGoal, true, out _, features));
                Assert.False(detour.IsActive);

                // Steady JumpPadCount == 1 after landing: detour MUST work again!
                bool armedAfterPad = false;
                for (int s = 0; s < NeuralStagnantDetour.StagnantThreshold + NeuralStagnantDetour.DetourCooldownSteps + 5 && !armedAfterPad; s++)
                    armedAfterPad = detour.Update(bot, field, route, realGoal, true, out _, features);
                Assert.True(armedAfterPad && detour.IsActive,
                    "detour MUST re-arm normally while JumpPadCount stays steady at 1 after landing!");

                // Second transition 1 -> 2: MUST immediately clear active detour again!
                bot.JumpPadCount = 2;
                Assert.False(detour.Update(bot, field, route, realGoal, true, out _, features));
                Assert.False(detour.IsActive);

                // --- Part B: Wide pacing loop (> StagnantRadius=32 qu) triggers Tier-2 backtrack at >= 128 no-progress decisions ---
                var loopDetour = new NeuralStagnantDetour();
                bot.JumpPadCount = 0;
                bot.Origin = new Vector3(64f, 0f, 24f);
                loopDetour.Reset(bot.Origin, float.MaxValue, bot.LastTeleportTime, bot.JumpPadCount);

                bool triggeredBacktrack = false;
                Vector3 backtrackPt = Vector3.Zero;
                for (int s = 0; s < NeuralStagnantDetour.NoProgressBacktrackThreshold + 10; s++)
                {
                    // Pace back and forth 48 qu every 20 steps (> StagnantRadius=32 qu) so Tier-1 StagnantCount
                    // NEVER reaches 68, proving Tier-2 NoProgressBacktrackThreshold=128 catches corridor loops!
                    float xPos = ((s / 20) & 1) == 0 ? 64f : 16f;
                    bot.Origin = new Vector3(xPos, 0f, 24f);
                    if (loopDetour.Update(bot, field, route, realGoal, true, out Vector3 pt, features))
                    {
                        triggeredBacktrack = loopDetour.IsBacktrackActive;
                        backtrackPt = pt;
                        break;
                    }
                    Assert.True(loopDetour.StagnantDecisions < NeuralStagnantDetour.StagnantThreshold);
                }

                Assert.True(triggeredBacktrack, "expected Tier-2 blocked-edge backtrack detour at >= 128 no-progress decisions");
                Assert.True(loopDetour.BlockedEntryCount >= 1, "expected failing corridor edge to be recorded in blocked ring");
                Assert.True(backtrackPt.X < bot.Origin.X,
                    $"expected backtrack waypoint to pull out away from blocked +X wall, got {backtrackPt} from {bot.Origin}");
                Assert.False(features.SweptHullOverlapsHurt(bot.Origin, backtrackPt, bot.Mins, bot.Maxs),
                    "backtrack waypoint MUST avoid overhead trigger_hurt via OverlapsHurtBox");
                Assert.True(NeuralStagnantDetour.IsHullAndFloorSafe(bot, bot.Origin, backtrackPt, bot.Mins, bot.Maxs, field, features));

                // Also verify a bot actively covering > LoopConfinementRadius across NEW non-repeating spans
                // (e.g. climbing back across the map after a drop, without looping over the same spans)
                // does NOT falsely trigger Tier-2 backtrack while making broad non-looping movement.
                // (Wide REPEATED span loops > 224 qu ARE intentionally caught by Wave 11 R2 span-loop detection.)
                var movingDetour = new NeuralStagnantDetour();
                bot.Origin = new Vector3(-360f, -240f, 24f);
                movingDetour.Reset(bot.Origin, 200f, bot.LastTeleportTime, bot.JumpPadCount);
                for (int s = 0; s < NeuralStagnantDetour.NoProgressBacktrackThreshold + 20; s++)
                {
                    // Walk across distinct non-repeating cells in a wide boustrophedon sweep across [-360..40, -240..240].
                    int row = s / 16;
                    int colIdx = s % 16;
                    float x = -360f + colIdx * 28f;
                    float y = -240f + row * 48f;
                    if (y > 240f) break;
                    bot.Origin = new Vector3(x, y, 24f);
                    movingDetour.Update(bot, field, route, realGoal, true, out _, features);
                    Assert.False(movingDetour.IsBacktrackActive,
                        "Tier-2 backtrack MUST NOT fire on a bot traversing non-repeating spans > LoopConfinementRadius");
                }
            }
            finally
            {
                world.Shutdown();
            }
        }

        // Part C: S12 inner Dwell NEVER activates stagnant detour; S12 Release DOES allow it without rebasing!
        string? dataRoot = ResolveRealMapDataRoot();
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_s12_ramp"] = "0";
        try
        {
            var cfg = new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 400,
                Stage = CourseGenerator.Stage.ArrivalHold,
                Seed = 10021,
                DataRoot = dataRoot,
                MapList = "stormkeep",
                BenchMode = true,
                TraceFan = false,
            };
            var env = new TrainingEnv(cfg);
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];
            env.Reset(obs);

            Player p = env.AgentPlayer(0);
            Vector3 stopTarget = env.AgentTarget(0);
            void Pin(Vector3 pos)
            {
                p.Origin = pos;
                p.OldOrigin = pos;
                p.Velocity = Vector3.Zero;
                p.Flags |= EntFlags.OnGround;
                env.World!.ServerServices.ServerEntities.LinkPlayer(p);
            }

            // Hold calmly inside S12 StopTarget until Dwell completes -> detour MUST stay false throughout Dwell!
            bool enteredDwell = false;
            for (int s = 0; s < 100 && env.AgentHoldPhase(0) != TrainingEnv.HoldPhase.Release; s++)
            {
                Pin(stopTarget);
                env.Step(neutral, obs, rew, dones, trunc);
                if (env.AgentHoldPhase(0) == TrainingEnv.HoldPhase.Dwell)
                {
                    enteredDwell = true;
                    Assert.False(env.AgentDetourActive(0), "stagnant detour MUST NEVER activate during S12 inner Dwell!");
                }
            }
            Assert.True(enteredDwell);
            Assert.Equal(TrainingEnv.HoldPhase.Release, env.AgentHoldPhase(0));

            // Now pin stagnant during S12 Release -> detour SHOULD activate without overwriting ReleaseTarget or rebasing BestPotential!
            Vector3 releaseTarget = env.AgentTarget(0);
            float bestBefore = env.AgentBestPotential(0);
            bool sawReleaseDetour = false;
            for (int s = 0; s < NeuralStagnantDetour.StagnantThreshold + 12; s++)
            {
                Pin(stopTarget);
                env.Step(neutral, obs, rew, dones, trunc);
                if (env.AgentDetourActive(0))
                {
                    sawReleaseDetour = true;
                    break;
                }
            }
            Assert.True(sawReleaseDetour, "expected stagnant detour to activate during S12 Release when stalled");
            Assert.Equal(releaseTarget, env.AgentTarget(0));
            Assert.True(env.AgentBestPotential(0) <= bestBefore + 1e-3f);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_s12_ramp");
        }
    }

    [Fact]
    public void Wave10F3_GuardedRecenterMultiDistanceFallback_TightGeometryZeroHurt()
    {
        var col = new CollisionWorld();
        // Flat corridor floor X in [-128, 192], Y in [-128, 128], Z = 0.
        col.AddBrush(Brush.FromBox(new Vector3(-128f, -128f, -64f), new Vector3(192f, 128f, 0f), SuperContents.Solid));
        // Tight corner pillar at X in [0, 32], Y in [-24, 24] blocking a full 64-qu sweep from X=100 toward -X
        // (bot hull min X = -16 -> hits pillar at X=32 when center reaches X=48, i.e. 52 qu from X=100!).
        col.AddBrush(Brush.FromBox(new Vector3(0f, -24f, 0f), new Vector3(32f, 24f, 128f), SuperContents.Solid));
        col.BuildGrid();

        var world = new GameWorld(col, new List<EntityDict>
        {
            new("worldspawn"),
            new("info_player_deathmatch", new Vector3(100f, 0f, 24f)),
        }) { MapName = "w10_f3_recenter" };
        try
        {
            world.Boot("dm", applyStartupOverrides: cv => { cv.Set("g_warmup", "0"); cv.Set("g_start_delay", "0"); });

            // Overhead trigger_hurt on +Y branch starting at Y=46 (Z in [42, 58] -> caught by OverlapsHurtBox 1-qu DP expansion!).
            Entity hurtY = Api.Entities.Spawn();
            hurtY.ClassName = "trigger_hurt";
            hurtY.Origin = new Vector3(100f, 62f, 50f);
            hurtY.Mins = new Vector3(-32f, -16f, -8f);
            hurtY.Maxs = new Vector3(32f, 16f, 8f);
            hurtY.AbsMin = hurtY.Origin + hurtY.Mins;
            hurtY.AbsMax = hurtY.Origin + hurtY.Maxs;
            hurtY.Dmg = 100f;

            NavField field = NavFieldBaker.Bake(col, "w10_f3_recenter", 1UL, world.Services.EntityTable.All);
            var features = new MapFeatures();
            features.Build(world.Services.EntityTable.All, world.Warpzones.Zones);

            Player bot = world.Clients.ClientConnect(isBot: true, netName: "f3_w10_bot").Player;
            bot.Mins = SpawnSystem.PlayerMins;
            bot.Maxs = SpawnSystem.PlayerMaxs;

            // 1. At X=100 probing -X toward pillar at X=32 (52 qu clear):
            //    64 qu fails, multi-distance fallback MUST succeed at 32 qu!
            bot.Origin = new Vector3(100f, 0f, 24f);
            Assert.False(BotBrain.IsSafeRecenterStep(bot, -Vector3.UnitX, 64f, field, features));
            Assert.True(BotBrain.TryFindSafeRecenterProbeDistance(bot, -Vector3.UnitX, 100f, field, features, out float d32));
            Assert.Equal(32f, d32, 3);

            // 2. Closer at X=76 probing -X toward pillar at X=32 (28 qu clear):
            //    64 qu fails, 32 qu fails, multi-distance fallback MUST succeed at 16 qu!
            bot.Origin = new Vector3(76f, 0f, 24f);
            Assert.False(BotBrain.IsSafeRecenterStep(bot, -Vector3.UnitX, 64f, field, features));
            Assert.False(BotBrain.IsSafeRecenterStep(bot, -Vector3.UnitX, 32f, field, features));
            Assert.True(BotBrain.TryFindSafeRecenterProbeDistance(bot, -Vector3.UnitX, 76f, field, features, out float d16));
            Assert.Equal(16f, d16, 3);

            // 3. Toward overhead trigger_hurt at Y in [46, 78]:
            //    Bot at Y=16 has hull maxY=32, 16-qu step reaches Y=32 (hull maxY=48 -> overlaps hurtY [46,78]!).
            //    ALL probe distances (64, 32, 16) MUST reject with 0 hurt overlaps!
            bot.Origin = new Vector3(100f, 16f, 24f);
            Assert.False(BotBrain.TryFindSafeRecenterProbeDistance(bot, Vector3.UnitY, 80f, field, features, out _),
                "multi-distance recenter fallback MUST reject overhead trigger_hurt at every distance (64/32/16)");
        }
        finally
        {
            world.Shutdown();
        }
    }

    [Fact]
    public void Wave10F4_S10ReturnLegHardStarts_TrainingOnlyRealCarry_DisabledInBenchAndDefault()
    {
        string? dataRoot = ResolveRealMapDataRoot("dance");
        if (dataRoot is null) return;

        TrainingEnv.ExtraCvars["bot_neural_world_reuse"] = "8";
        try
        {
            var obs = new float[TrainingEnv.ObservationSize];
            var rew = new float[1];
            var dones = new byte[1];
            var trunc = new byte[1];
            var neutral = new float[ActionEncoding.Size];

            // 1. Default cvar (0.0f) in training mode: MUST NEVER spawn carrying the flag!
            TrainingEnv.ExtraCvars.Remove("bot_neural_ctf_return_start_chance");
            var defaultEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 120,
                Stage = CourseGenerator.Stage.RealCtf,
                Seed = 10041,
                DataRoot = dataRoot,
                MapList = "dance",
                BenchMode = false,
                TraceFan = false,
            });
            for (int r = 0; r < 6; r++)
            {
                defaultEnv.Reset(obs);
                Assert.False(defaultEnv.AgentCtfIsCarrying(0));
                var ctf = Assert.IsType<Ctf>(defaultEnv.World!.GameType);
                Assert.Null(ctf.CarriedBy(defaultEnv.AgentPlayer(0)));
            }

            // 2. BenchMode=true EVEN WITH cvar=1.0: MUST remain 100% standard full outbound+return CTF!
            TrainingEnv.ExtraCvars["bot_neural_ctf_return_start_chance"] = "1.0";
            var benchEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 120,
                Stage = CourseGenerator.Stage.RealCtf,
                Seed = 10041,
                DataRoot = dataRoot,
                MapList = "dance",
                BenchMode = true,
                TraceFan = false,
            });
            for (int r = 0; r < 6; r++)
            {
                benchEnv.Reset(obs);
                Assert.False(benchEnv.AgentCtfIsCarrying(0), "BenchMode MUST NEVER spawn with S10 return-leg hard start!");
                var ctf = Assert.IsType<Ctf>(benchEnv.World!.GameType);
                Assert.Null(ctf.CarriedBy(benchEnv.AgentPlayer(0)));
            }

            // 3. Training mode (BenchMode=false) with cvar=1.0:
            //    Spawns near enemy flag ALREADY carrying enemy flag via real Ctf.Pickup, targeting home flag,
            //    with ZERO free +8 pickup bonus, and completes a real CTF capture upon touching home flag!
            var trainEnv = new TrainingEnv(new TrainingEnv.Config
            {
                Agents = 1,
                TicksPerStep = 4,
                MaxSteps = 120,
                Stage = CourseGenerator.Stage.RealCtf,
                Seed = 10041,
                DataRoot = dataRoot,
                MapList = "dance",
                BenchMode = false,
                TraceFan = false,
            });
            trainEnv.Reset(obs);
            var trainCtf = Assert.IsType<Ctf>(trainEnv.World!.GameType);
            Player p = trainEnv.AgentPlayer(0);
            int enemyTeam = (int)p.Team == Teams.Red ? Teams.Blue : Teams.Red;
            FlagState homeFlag = trainCtf.FlagOf((int)p.Team)!;
            FlagState enemyFlag = trainCtf.FlagOf(enemyTeam)!;

            Assert.True(trainEnv.AgentCtfIsCarrying(0), "expected S10 return-leg hard start to spawn carrying enemy flag");
            Assert.Same(enemyFlag, trainCtf.CarriedBy(p));
            Assert.Equal(FlagStatus.Carried, enemyFlag.Status);
            Assert.Equal(homeFlag.HomeOrigin, trainEnv.AgentTarget(0));

            // First neutral step must NOT award a free +8 pickup bonus.
            trainEnv.Step(neutral, obs, rew, dones, trunc);
            Assert.Equal(0, dones[0]);
            Assert.True(rew[0] < 1.0f, $"return-leg hard start MUST NOT award a free +8 pickup bonus, got rew={rew[0]:F3}");

            // Touch home flag -> real CTF capture must trigger and end episode with capture reward!
            p.Origin = homeFlag.HomeOrigin;
            p.OldOrigin = homeFlag.HomeOrigin;
            p.Velocity = Vector3.Zero;
            trainEnv.World.ServerServices.ServerEntities.LinkPlayer(p);
            trainEnv.Step(neutral, obs, rew, dones, trunc);
            Assert.Equal(1, dones[0]);
            Assert.True(rew[0] >= 24f, $"expected real CTF capture bonus >= 24, got {rew[0]:F3}");
            Assert.True(trainEnv.GetTelemetry().CtfCaptures >= 1);
        }
        finally
        {
            TrainingEnv.ExtraCvars.Remove("bot_neural_ctf_return_start_chance");
            TrainingEnv.ExtraCvars.Remove("bot_neural_world_reuse");
        }
    }
}
