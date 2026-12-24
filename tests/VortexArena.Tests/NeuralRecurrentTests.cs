using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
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

        // Warm up JIT before measuring.
        for (int i = 0; i < 64; i++) net.Evaluate(obs, scratch, output);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 500; i++) net.Evaluate(obs, scratch, output);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0L, allocated);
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

        // Permitted with --bench AND --policy.
        Assert.True(VortexArena.NeuralHost.Program.ValidateCliArgs(
            new[] { "--bench", "1000", "--stage", "6", "--policy", "model.vxpw", "--eval-held-out" },
            out string? errOk));
        Assert.Null(errOk);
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
}
