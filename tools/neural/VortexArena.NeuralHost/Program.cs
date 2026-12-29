using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using VortexArena.Common.Gameplay;
using VortexArena.Server.Bot.Neural;

namespace VortexArena.NeuralHost;

/// <summary>
/// The environment host. Listens on a localhost port, accepts one trainer, and serves
/// reset/step/observation/reward until the trainer closes.
///
/// <code>
/// va-neural-host --port 7801 --agents 8 --stage 1 --seed 1 --data path/to/data
/// va-neural-host --bench 2000                                 # no trainer: measure steps/s and exit
/// va-neural-host --export-contract-fixture path/to/dir        # export S1-A cross-language CI fixtures
/// </code>
/// </summary>
public static class Program
{
    private const int ProtocolVersion = 2;

    /// <summary>Validate CLI flag combinations (exposed for unit tests of safety guards such as <c>--eval-held-out</c>).</summary>
    public static bool ValidateCliArgs(string[] args, out string? error)
        => Options.Parse(args, applyExtraCvars: false).Validate(out error);

    /// <summary>
    /// Return the optional Wave 20 W20-F1 <c>StepResult</c> supervision trailer length in bytes
    /// (<c>0</c> when <see cref="TrainingEnv.TrainSupervisionActive"/> is false; <c>4 + 6 * agents</c> when true).
    /// </summary>
    public static int GetStepResultSupervisionTrailerLength(TrainingEnv env)
        => env.TrainSupervisionActive ? (4 + 6 * env.AgentCount) : 0;

    /// <summary>
    /// Zero-allocation serialization of the Wave 20 W20-F1 <c>StepResult</c> supervision trailer
    /// (<c>[u32 magic 0x32505553 "SUP2"][u8 flags[agents]][u8 move[agents]][u32 safe_mask[agents]]</c>) when
    /// <see cref="TrainingEnv.TrainSupervisionActive"/> is true; writes 0 bytes when inactive.
    /// </summary>
    public static int WriteStepResultSupervisionTrailer(TrainingEnv env, Span<byte> dst)
    {
        if (!env.TrainSupervisionActive)
            return 0;
        int agents = env.AgentCount;
        int needed = 4 + 6 * agents;
        if (dst.Length < needed)
            throw new ArgumentException($"need at least {needed} bytes for supervision trailer", nameof(dst));
        BinaryPrimitives.WriteUInt32LittleEndian(dst[0..4], TrainingEnv.TrainSupervisionTrailerMagic);
        Span<uint> masks = agents <= 256 ? stackalloc uint[agents] : new uint[agents];
        env.CopyTrainSupervision(dst.Slice(4, agents), dst.Slice(4 + agents, agents), masks);
        int maskOff = 4 + 2 * agents;
        for (int i = 0; i < agents; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(dst.Slice(maskOff + i * 4, 4), masks[i]);
        return needed;
    }

    private sealed class NoopNotificationSink : INotificationSink
    {
        public static readonly NoopNotificationSink Instance = new();
        public void Dispatch(in NotificationDispatch dispatch) { }
    }

    private sealed class NoopEffectSink : IEffectSink
    {
        public static readonly NoopEffectSink Instance = new();
        public void Emit(in EffectRequest request) { }
        public void Emit(FireballBlastEffect effect) { }
        public void Emit(AttachedDamageHit hit) { }
    }

    /// <summary>
    /// Replace default in-memory recording sinks with no-ops for headless NeuralHost training/bench runs so
    /// static notification and effect logs never retain retired <c>Player</c>/<c>GameWorld</c> graphs.
    /// </summary>
    public static void InstallHeadlessNoopSinks()
    {
        NotificationSystem.Sink = NoopNotificationSink.Instance;
        EffectEmitter.Sink = NoopEffectSink.Instance;
    }

    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Console.Error.WriteLine($"[neural-host] UNHANDLED on a background thread: {e.ExceptionObject}");
            Console.Error.Flush();
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Console.Error.WriteLine($"[neural-host] unobserved task exception: {e.Exception}");
            Console.Error.Flush();
            e.SetObserved();
        };

        var opts = Options.Parse(args);
        if (opts.ShowHelp)
        {
            Console.WriteLine(Options.Usage);
            return 0;
        }

        if (!opts.Validate(out string? optError))
        {
            Console.Error.WriteLine($"[neural-host] ERROR: {optError}");
            return 2;
        }

        if (opts.ExportContractFixtureDir is not null)
            return ExportContractFixture(opts.ExportContractFixtureDir);

        if (opts.VerifyWeights is not null)
            return VerifyWeights(opts.VerifyWeights);

        if (opts.BenchSteps > 0)
            return RunBenchmark(opts);

        return RunServer(opts);
    }

    // =============================================================================================
    // S1-A cross-contract CI fixture exporter
    // =============================================================================================

    private static int ExportContractFixture(string dir)
    {
        Directory.CreateDirectory(dir);
        string vxpwPath = Path.Combine(dir, "contract_fixture.vxpw");
        string jsonPath = Path.Combine(dir, "contract_fixture.json");

        const int hiddenWidth = 256;
        const int hiddenLayers = 2;
        const int seed = 20261223;
        int obsSize = NeuralObservation.Size;
        int actLogits = ActionSpace.Size;

        // Deterministic non-zero obsMean and non-unit obsStd so normalization parity is tested directly.
        var obsMean = new float[obsSize];
        var obsStd = new float[obsSize];
        for (int i = 0; i < obsSize; i++)
        {
            obsMean[i] = MathF.Sin(i * 0.23f + 0.4f) * 0.65f;
            obsStd[i] = 0.45f + ((i * 13 + 3) % 17) * 0.08f;
        }

        PolicyNetwork created = PolicyNetwork.CreateUntrained(
            obsSize, actLogits, hiddenWidth: hiddenWidth, hiddenLayers: hiddenLayers,
            seed: seed, obsMean: obsMean, obsStd: obsStd, label: "contract-fixture");

        using (FileStream fs = File.Create(vxpwPath))
            created.Write(fs);

        // Reload from disk so the exported JSON logits reflect the exact float32 file bytes.
        PolicyNetwork? net = PolicyNetwork.Load(vxpwPath, out string? error);
        if (net is null)
        {
            Console.Error.WriteLine($"[contract-fixture] FAILED to reload {vxpwPath}: {error}");
            return 1;
        }

        var sampleSpecs = new (string Name, float[] Obs, bool WeaponAllowed, bool[] WeaponReady)[]
        {
            ("normal_all_weapons", BuildSampleObs(obsSize, 0), true, new[] { true, true, true }),
            ("negative_no_weapon_permit", BuildSampleObs(obsSize, 1), false, new[] { true, true, true }),
            ("extreme_clipping_partial_weapons", BuildSampleObs(obsSize, 2), true, new[] { false, true, false }),
            ("mixed_no_weapons_ready", BuildSampleObs(obsSize, 3), true, new[] { false, false, false }),
        };

        var scratch = new PolicyNetwork.Scratch(net);
        var logits = new float[actLogits];
        var sampleEntries = new object[sampleSpecs.Length];

        for (int s = 0; s < sampleSpecs.Length; s++)
        {
            (string name, float[] obs, bool weaponAllowed, bool[] weaponReady) = sampleSpecs[s];
            // Stamp the weapon-ready and weapon-permit flags into the observation's weapon section so the
            // recorded observation and explicit mask flags are self-consistent (matching NeuralObservation.Build
            // and Python's extract_weapon_mask).
            for (int wi = 0; wi < 3 && wi < weaponReady.Length; wi++)
                obs[NeuralObservation.OffWeapon + 8 + wi] = weaponReady[wi] ? 1f : 0f;
            obs[NeuralObservation.OffWeapon + 11] = weaponAllowed ? 1f : 0f;

            net.Evaluate(obs, scratch, logits);
            NeuralAction decoded = ActionSpace.Decode(logits, weaponAllowed, weaponReady);

            sampleEntries[s] = new
            {
                name,
                obs,
                weapon_allowed = weaponAllowed,
                weapon_ready = weaponReady,
                logits = (float[])logits.Clone(),
                action = new
                {
                    move_index = MoveIndexOf(decoded),
                    move_forward = decoded.MoveForward,
                    move_right = decoded.MoveRight,
                    jump = decoded.Jump,
                    crouch = decoded.Crouch,
                    attack1 = decoded.Attack1,
                    attack2 = decoded.Attack2,
                    weapon_select = decoded.WeaponSelect,
                    yaw_delta = decoded.YawDelta,
                    pitch_delta = decoded.PitchDelta,
                },
            };
        }

        var payload = new
        {
            layout_descriptor = NeuralLayoutDescriptor.Build(),
            layout_fingerprint = NeuralLayoutDescriptor.ShortForm,
            obs_size = obsSize,
            action_logits = actLogits,
            wire_action_size = ActionEncoding.Size,
            weights_version = PolicyNetwork.Version,
            hidden_width = hiddenWidth,
            hidden_layers = hiddenLayers,
            samples = sampleEntries,
        };

        var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(payload, jsonOpts) + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Console.WriteLine($"[contract-fixture] wrote {vxpwPath} ({new FileInfo(vxpwPath).Length:N0} bytes)");
        Console.WriteLine($"[contract-fixture] wrote {jsonPath} ({sampleSpecs.Length} samples, layout {NeuralLayoutDescriptor.ShortForm})");

        return ExportRecurrentContractFixture(dir);
    }

    private static int ExportRecurrentContractFixture(string dir)
    {
        string vxpwPath = Path.Combine(dir, "contract_recurrent.vxpw");
        string jsonPath = Path.Combine(dir, "contract_recurrent.json");

        const int trunkWidth = 64;
        const int trunkLayers = 2;
        const int gruHidden = 32;
        const bool skipConcat = true;
        const int seed = 20261224;
        const int agentCount = 2;
        const int stepsPerAgent = 64;
        int obsSize = NeuralObservation.Size;
        int actLogits = ActionSpace.Size;

        // Deterministic non-zero obs_mean and non-unit positive obs_std for normalization parity.
        var obsMean = new float[obsSize];
        var obsStd = new float[obsSize];
        for (int i = 0; i < obsSize; i++)
        {
            obsMean[i] = MathF.Sin(i * 0.29f - 0.3f) * 0.72f + MathF.Cos(i * 0.07f) * 0.18f;
            obsStd[i] = 0.35f + ((i * 11 + 5) % 19) * 0.09f;
        }

        PolicyNetwork created = PolicyNetwork.CreateUntrainedRecurrent(
            obsSize, actLogits, trunkWidth: trunkWidth, trunkLayers: trunkLayers,
            gruHidden: gruHidden, skipConcat: skipConcat, seed: seed,
            obsMean: obsMean, obsStd: obsStd, label: "contract-recurrent", nonZeroBiases: true);

        created.SaveV2(vxpwPath);

        // Reload from disk so JSON reflects the exact deserialized float32 file bytes.
        PolicyNetwork? net = PolicyNetwork.Load(vxpwPath, out string? error);
        if (net is null)
        {
            Console.Error.WriteLine($"[contract-recurrent] FAILED to reload {vxpwPath}: {error}");
            return 1;
        }

        var scratches = new PolicyNetwork.Scratch[agentCount];
        var refHidden = new float[agentCount][];
        for (int a = 0; a < agentCount; a++)
        {
            scratches[a] = new PolicyNetwork.Scratch(net);
            refHidden[a] = new float[gruHidden];
        }

        var logits = new float[actLogits];
        var refLogits = new float[actLogits];
        var entries = new object[stepsPerAgent * agentCount];
        float maxSimdDrift = 0f;
        int idx = 0;

        for (int step = 0; step < stepsPerAgent; step++)
        {
            for (int agentId = 0; agentId < agentCount; agentId++)
            {
                bool resetBefore = agentId == 0
                    ? (step is 0 or 17 or 43)
                    : (step is 0 or 31);

                if (resetBefore)
                {
                    scratches[agentId].Reset();
                    Array.Clear(refHidden[agentId]);
                }

                float[] hIn = scratches[agentId].HiddenState.ToArray();

                // Diverse weapon mask states across steps and agents, stamped into raw obs.
                int maskCode = (step * 3 + agentId * 5) % 8;
                bool[] weaponReady = maskCode switch
                {
                    0 => new[] { true, true, true },
                    1 => new[] { true, false, true },
                    2 => new[] { false, true, false },
                    3 => new[] { false, false, false },
                    4 => new[] { true, true, false },
                    5 => new[] { false, false, true },
                    6 => new[] { true, false, false },
                    _ => new[] { false, true, true },
                };
                bool weaponPermit = ((step + agentId * 2) % 3) != 1;

                float[] obs = BuildRecurrentSampleObs(obsSize, step, agentId);
                for (int wi = 0; wi < 3; wi++)
                    obs[NeuralObservation.OffWeapon + 8 + wi] = weaponReady[wi] ? 1f : 0f;
                obs[NeuralObservation.OffWeapon + 11] = weaponPermit ? 1f : 0f;

                net.Evaluate(obs, scratches[agentId], logits);
                net.EvaluateScalarReference(obs, refHidden[agentId], refLogits);

                float[] hOut = scratches[agentId].HiddenState.ToArray();
                for (int k = 0; k < actLogits; k++)
                    maxSimdDrift = MathF.Max(maxSimdDrift, MathF.Abs(logits[k] - refLogits[k]));
                for (int k = 0; k < gruHidden; k++)
                    maxSimdDrift = MathF.Max(maxSimdDrift, MathF.Abs(hOut[k] - refHidden[agentId][k]));

                NeuralAction decoded = ActionSpace.Decode(logits, weaponPermit, weaponReady);

                entries[idx++] = new
                {
                    step,
                    agent_id = agentId,
                    reset_before = resetBefore,
                    obs,
                    weapon_ready = weaponReady,
                    weapon_permit = weaponPermit,
                    h_in = hIn,
                    h_out = hOut,
                    logits = (float[])logits.Clone(),
                    action = new
                    {
                        move_index = MoveIndexOf(decoded),
                        move_forward = decoded.MoveForward,
                        move_right = decoded.MoveRight,
                        jump = decoded.Jump,
                        crouch = decoded.Crouch,
                        attack1 = decoded.Attack1,
                        attack2 = decoded.Attack2,
                        weapon_select = decoded.WeaponSelect,
                        yaw_delta = decoded.YawDelta,
                        pitch_delta = decoded.PitchDelta,
                    },
                };
            }
        }

        if (maxSimdDrift >= 1e-5f)
        {
            Console.Error.WriteLine($"[contract-recurrent] FAILED: SIMD vs scalar drift {maxSimdDrift:E2} >= 1e-5");
            return 1;
        }

        var payload = new
        {
            layout_descriptor = NeuralLayoutDescriptor.Build(),
            layout_fingerprint = NeuralLayoutDescriptor.ShortForm,
            obs_size = obsSize,
            action_logits = actLogits,
            wire_action_size = ActionEncoding.Size,
            weights_version = PolicyNetwork.Version2,
            trunk_width = trunkWidth,
            trunk_layers = trunkLayers,
            gru_hidden = gruHidden,
            flags = PolicyNetwork.FlagSkipConcat,
            skip_concat = skipConcat,
            agent_count = agentCount,
            steps_per_agent = stepsPerAgent,
            steps = entries,
        };

        var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(payload, jsonOpts) + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Console.WriteLine($"[contract-recurrent] wrote {vxpwPath} ({new FileInfo(vxpwPath).Length:N0} bytes)");
        Console.WriteLine($"[contract-recurrent] wrote {jsonPath} ({entries.Length} entries, max SIMD/scalar drift {maxSimdDrift:E2}, layout {NeuralLayoutDescriptor.ShortForm})");
        return 0;
    }

    private static float[] BuildRecurrentSampleObs(int size, int step, int agentId)
    {
        var obs = new float[size];
        int mode = (step + agentId * 3) % 11;
        float phase = step * 0.41f + agentId * 1.73f;
        if (mode == 5)
        {
            // Extreme values to exercise +/-10 sigma observation clipping.
            for (int i = 0; i < size; i++)
                obs[i] = ((i + step + agentId) % 2 == 0 ? 1f : -1f) * (20f + ((i * 7 + step) % 9) * 11f);
        }
        else if (mode == 8)
        {
            // Sparse / mixed zeros.
            for (int i = 0; i < size; i++)
                obs[i] = ((i + step) % 4 == 0) ? 0f : MathF.Sin(i * 0.89f + phase) * 2.8f;
        }
        else if (agentId == 1)
        {
            for (int i = 0; i < size; i++)
                obs[i] = -0.55f + MathF.Cos(i * 0.21f + phase) * 1.45f + MathF.Sin(i * 0.53f - phase * 0.5f) * 0.4f;
        }
        else
        {
            for (int i = 0; i < size; i++)
                obs[i] = MathF.Sin(i * 0.33f + phase) * 0.95f + MathF.Cos(i * 0.13f - phase * 0.7f) * 0.45f;
        }
        return obs;
    }

    private static float[] BuildSampleObs(int size, int kind)
    {
        var obs = new float[size];
        switch (kind)
        {
            case 0:
                for (int i = 0; i < size; i++)
                    obs[i] = MathF.Sin(i * 0.37f) * 0.85f + MathF.Cos(i * 0.11f) * 0.25f;
                break;
            case 1:
                for (int i = 0; i < size; i++)
                    obs[i] = -0.75f + MathF.Cos(i * 0.19f) * 1.35f;
                break;
            case 2:
                for (int i = 0; i < size; i++)
                    obs[i] = (i % 2 == 0 ? 1f : -1f) * (25f + (i % 7) * 12f);
                break;
            default:
                for (int i = 0; i < size; i++)
                    obs[i] = (i % 5 == 0) ? 0f : MathF.Sin(i * 1.13f) * 3.2f;
                break;
        }
        return obs;
    }

    // =============================================================================================
    // verify-weights
    // =============================================================================================

    private static int VerifyWeights(string path)
    {
        PolicyNetwork? net = PolicyNetwork.Load(path, out string? error);
        if (net is null)
        {
            Console.Error.WriteLine($"[verify] FAILED to load {path}: {error}");
            return 1;
        }

        Console.WriteLine($"label          {net.Label}");
        Console.WriteLine($"format         v{net.FileVersion} " +
                          (net.IsRecurrent
                              ? $"(recurrent MLP+GRU, trunk={net.TrunkLayerCount}, H={net.GruHiddenSize}, skip_concat={net.HasSkipConcat})"
                              : "(feed-forward MLP)"));
        if (net.IsRecurrent)
            Console.WriteLine($"fingerprint    0x{net.LayoutFingerprint:x16}");
        Console.WriteLine($"input          {net.InputSize} (this build supports {NeuralObservation.Size}, {NeuralObservation.V2Size}, or legacy {NeuralObservation.LegacySize})");
        Console.WriteLine($"output         {net.OutputSize} (this build expects {ActionSpace.Size})");
        Console.WriteLine($"parameters     {net.ParameterCount:N0}");
        Console.WriteLine($"widest layer   {net.MaxLayerWidth}");

        if (!NeuralLayoutDescriptor.IsSupportedPolicyShape(net))
        {
            Console.Error.WriteLine("[verify] FAILED: shape/contract does not match this build's observation/action layout");
            return 1;
        }

        var obs = new float[net.InputSize];
        for (int i = 0; i < obs.Length; i++) obs[i] = MathF.Sin(i * 0.37f);
        var output = new float[net.OutputSize];
        var refOutput = new float[net.OutputSize];
        var scratch = new PolicyNetwork.Scratch(net);
        var refScratch = new PolicyNetwork.Scratch(net);

        // Verify SIMD vs scalar reference accuracy over a multi-step sequence (per-pair rel+abs logits & abs hidden, Astra F5).
        float maxDrift = 0f;
        float maxNormRatio = 0f;
        float worstA = 0f, worstB = 0f;
        int worstStep = 0, worstIdx = 0;
        float maxHDrift = 0f;
        bool nonFiniteParity = false;
        int paritySteps = net.IsRecurrent ? 16 : 1;
        for (int s = 0; s < paritySteps; s++)
        {
            for (int i = 0; i < obs.Length; i++) obs[i] = MathF.Sin(i * 0.37f + s * 0.51f);
            net.Evaluate(obs, scratch, output);
            net.EvaluateScalarReference(obs, refScratch, refOutput);
            for (int k = 0; k < output.Length; k++)
            {
                float a = output[k], b = refOutput[k];
                if (!float.IsFinite(a) || !float.IsFinite(b)) { nonFiniteParity = true; continue; }
                float diff = MathF.Abs(a - b);
                float maxAbs = MathF.Max(MathF.Abs(a), MathF.Abs(b));
                float tol = 1e-5f + 2e-6f * maxAbs;
                float ratio = diff / tol;
                maxDrift = MathF.Max(maxDrift, diff);
                if (ratio > maxNormRatio) { maxNormRatio = ratio; worstA = a; worstB = b; worstStep = s; worstIdx = k; }
            }
            if (net.IsRecurrent)
            {
                ReadOnlySpan<float> hSimd = scratch.HiddenState;
                ReadOnlySpan<float> hRef = refScratch.HiddenState;
                for (int k = 0; k < hSimd.Length; k++)
                {
                    if (!float.IsFinite(hSimd[k]) || !float.IsFinite(hRef[k])) { nonFiniteParity = true; continue; }
                    maxHDrift = MathF.Max(maxHDrift, MathF.Abs(hSimd[k] - hRef[k]));
                }
            }
        }
        if (nonFiniteParity || maxNormRatio > 1f || maxHDrift >= 1e-5f)
        {
            Console.Error.WriteLine(
                $"[verify] FAILED: SIMD vs scalar reference drift logits={maxDrift:E2} " +
                $"(worst step={worstStep} idx={worstIdx} simd={worstA:G7} ref={worstB:G7} normRatio={maxNormRatio:F3}) " +
                $"h={maxHDrift:E2} nonFinite={nonFiniteParity}");
            return 1;
        }

        for (int i = 0; i < obs.Length; i++) obs[i] = MathF.Sin(i * 0.37f);
        scratch.Reset();

        // Warm up JIT before timing and allocation check.
        for (int i = 0; i < 500; i++) net.Evaluate(obs, scratch, output);

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) net.Evaluate(obs, scratch, output);
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        scratch.Reset();
        var sw = Stopwatch.StartNew();
        const int iterations = 20000;
        for (int i = 0; i < iterations; i++) net.Evaluate(obs, scratch, output);
        sw.Stop();

        foreach (float v in output)
        {
            if (float.IsFinite(v)) continue;
            Console.Error.WriteLine("[verify] FAILED: forward pass produced a non-finite output");
            return 1;
        }
        foreach (float h in scratch.HiddenState)
        {
            if (float.IsFinite(h)) continue;
            Console.Error.WriteLine("[verify] FAILED: forward pass produced a non-finite GRU hidden state");
            return 1;
        }

        double usPerEval = sw.Elapsed.TotalMilliseconds * 1000.0 / iterations;
        Console.WriteLine($"simd/scalar    max abs diff {maxDrift:E2}");
        Console.WriteLine($"allocations    {allocBytes} bytes across 1,000 evals");
        Console.WriteLine($"forward pass   {usPerEval:F2} us  ({1000.0 / usPerEval:F0}/ms)");
        Console.WriteLine($"16 bots @16Hz  {usPerEval * 256 / 1000.0:F3} ms/s of CPU " +
                          $"({usPerEval * 256 / 10000.0:F3}% of one core)");
        Console.WriteLine($"16 bots @20Hz  {usPerEval * 320 / 1000.0:F3} ms/s of CPU " +
                          $"({usPerEval * 320 / 10000.0:F3}% of one core)");

        ReadOnlySpan<bool> allReady = stackalloc bool[] { true, true, true };
        NeuralAction action = ActionSpace.Decode(output, weaponAllowed: true, allReady);
        Console.WriteLine($"sample action  move ({action.MoveForward:+0.00;-0.00}, {action.MoveRight:+0.00;-0.00}) " +
                          $"jump {action.Jump} yaw {action.YawDelta:+0.0;-0.0} pitch {action.PitchDelta:+0.0;-0.0} " +
                          $"weapon {action.WeaponSelect}");
        Console.WriteLine("[verify] OK");
        return 0;
    }

    // =============================================================================================
    // serve
    // =============================================================================================

    internal static int RunServer(Options opts)
    {
        if (opts.EvalPolicyFlagged || !string.IsNullOrWhiteSpace(opts.PolicyPath))
        {
            Console.Error.WriteLine(
                "[neural-host] ERROR: policy evaluation (--policy / --eval-policy) cannot enter training server mode");
            return 2;
        }

        InstallHeadlessNoopSinks();

        IPAddress bind = IPAddress.Loopback;
        if (opts.Bind.Length > 0 && !IPAddress.TryParse(opts.Bind, out bind!))
        {
            Console.Error.WriteLine($"[neural-host] --bind {opts.Bind} is not an IP address");
            return 2;
        }

        var listener = new TcpListener(bind, opts.Port);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Console.WriteLine($"PORT {port}");
        Console.Out.Flush();
        Console.Error.WriteLine($"[neural-host] listening on {bind}:{port}");

        using TcpClient client = listener.AcceptTcpClient();
        client.NoDelay = true;
        client.SendBufferSize = 4 << 20;
        client.ReceiveBufferSize = 4 << 20;
        listener.Stop();
        Console.Error.WriteLine("[neural-host] trainer connected");

        using NetworkStream stream = client.GetStream();
        var frames = new Frames(stream);

        TrainingEnv? env = null;
        TrainingEnv.Config? cfg = null;
        int agents = 0, obsSize = 0;
        float[] observations = Array.Empty<float>();
        float[] rewards = Array.Empty<float>();
        byte[] dones = Array.Empty<byte>();
        byte[] truncated = Array.Empty<byte>();
        float[] actions = Array.Empty<float>();
        int resets = 0;
        long stepCount = 0;

        try
        {
            while (frames.TryRead(out OpCode op, out ReadOnlySpan<byte> body))
            {
                switch (op)
                {
                    case OpCode.Hello:
                    {
                        cfg = ReadHello(body, out int version);
                        if (version != ProtocolVersion)
                        {
                            SendError(frames, $"protocol version {version}, host speaks {ProtocolVersion}");
                            return 2;
                        }
                        if (opts.DataRoot.Length > 0 && !string.Equals(opts.DataRoot, cfg.DataRoot, StringComparison.Ordinal))
                        {
                            Console.Error.WriteLine(
                                $"[neural-host] using local --data {opts.DataRoot} instead of the trainer's {cfg.DataRoot}");
                            cfg.DataRoot = opts.DataRoot;
                        }
                        if (TrainingEnv.StageUsesRealMaps(cfg.Stage) && string.IsNullOrWhiteSpace(cfg.DataRoot))
                        {
                            SendError(frames,
                                $"stage {cfg.Stage} requires real map data (--data / DataRoot), refusing silent generated fallback");
                            return 2;
                        }
                        if (TrainingEnv.IsObjectiveStage(cfg.Stage) && cfg.Agents != 1)
                        {
                            SendError(frames, TrainingEnv.SingleLearnerObjectiveStageError);
                            return 2;
                        }
                        if (!string.IsNullOrWhiteSpace(opts.FailureReplayDir))
                        {
                            cfg.FailureReplayDir = opts.FailureReplayDir;
                            cfg.FailureReplayHostId = opts.FailureReplayHost >= 0 ? opts.FailureReplayHost : 0;
                        }
                        if (!string.IsNullOrWhiteSpace(opts.FailureReplayRunId))
                            cfg.FailureReplayRunId = opts.FailureReplayRunId;
                        if (opts.FailureReplayGenerationExplicit)
                            cfg.FailureReplayGeneration = opts.FailureReplayGeneration;

                        bool replayEnabled = !string.IsNullOrWhiteSpace(cfg.FailureReplayDir)
                            || opts.ReplayCvarRequested
                            || (TrainingEnv.ExtraCvars.TryGetValue("bot_neural_failure_replay", out string? rVal)
                                && float.TryParse(rVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float rf)
                                && rf != 0f);
                        if (replayEnabled && cfg.Agents != 1)
                        {
                            SendError(frames, "failure replay requires agents == 1 (single learner per host)");
                            return 2;
                        }

                        // Wave 18 W18-B: negotiate observation width (322, 576, or 608) via optional HELLO field or --obs-size.
                        if (opts.ObsSizeExplicit && cfg.ObsSize > 0 && opts.ObsSize != cfg.ObsSize)
                        {
                            SendError(frames,
                                $"observation size conflict: --obs-size {opts.ObsSize} vs HELLO requested {cfg.ObsSize}");
                            return 2;
                        }
                        int negotiatedObsSize = cfg.ObsSize > 0
                            ? cfg.ObsSize
                            : (opts.ObsSizeExplicit ? opts.ObsSize : NeuralObservation.Size);
                        if (!NeuralLayoutDescriptor.IsSupportedInputSize(negotiatedObsSize))
                        {
                            SendError(frames,
                                $"unsupported observation size {negotiatedObsSize}; expected {NeuralObservation.LegacySize}, {NeuralObservation.V2Size}, or {NeuralObservation.Size}");
                            return 2;
                        }
                        cfg.ObsSize = negotiatedObsSize;

                        env = new TrainingEnv(cfg) { Log = m => Console.Error.WriteLine(m) };
                        agents = cfg.Agents;
                        obsSize = env.ActiveObservationSize;
                        observations = new float[agents * obsSize];
                        rewards = new float[agents];
                        dones = new byte[agents];
                        truncated = new byte[agents];
                        actions = new float[agents * ActionEncoding.Size];

                        string descriptor = NeuralLayoutDescriptor.BuildForSize(obsSize);
                        ulong layoutFp = NeuralLayoutDescriptor.Fingerprint(descriptor);
                        byte[] descUtf8 = Encoding.UTF8.GetBytes(descriptor);
                        int ackLen = 16 + 2 + descUtf8.Length;
                        Span<byte> dst = frames.ReserveSendPayload(ackLen);
                        BinaryPrimitives.WriteInt32LittleEndian(dst[0..4], obsSize);
                        BinaryPrimitives.WriteInt32LittleEndian(dst[4..8], ActionEncoding.Size);
                        BinaryPrimitives.WriteInt32LittleEndian(dst[8..12], agents);
                        BinaryPrimitives.WriteInt32LittleEndian(dst[12..16], cfg.TicksPerStep);
                        BinaryPrimitives.WriteUInt16LittleEndian(dst[16..18], (ushort)descUtf8.Length);
                        descUtf8.CopyTo(dst[18..]);
                        frames.CommitSend(OpCode.HelloAck, ackLen);

                        Console.Error.WriteLine(
                            $"[neural-host] {agents} agents, obs {obsSize}, action {ActionEncoding.Size}, " +
                            $"stage {cfg.Stage}, {cfg.TicksPerStep} ticks/step, " +
                            $"layout {layoutFp:x16}");
                        break;
                    }

                    case OpCode.Reset:
                    {
                        if (env is null) { SendError(frames, "reset before hello"); return 2; }
                        resets++;
                        long resetStart = Stopwatch.GetTimestamp();
                        if (opts.Debug)
                            Console.Error.WriteLine($"[neural-host] reset {resets} begin, " +
                                                    $"{GC.GetTotalMemory(false) / (1024 * 1024)} MB managed");
                        int obsBytesLen = agents * obsSize * sizeof(float);
                        if (BitConverter.IsLittleEndian)
                        {
                            Span<byte> dst = frames.ReserveSendPayload(obsBytesLen);
                            env.Reset(MemoryMarshal.Cast<byte, float>(dst));
                            double resetMs = (Stopwatch.GetTimestamp() - resetStart) * 1000.0 / Stopwatch.Frequency;
                            if (opts.Debug)
                                Console.Error.WriteLine($"[neural-host] reset {resets} ok in {resetMs:F0} ms");
                            else if (resetMs > 3000)
                                Console.Error.WriteLine($"[neural-host] reset {resets} took {resetMs / 1000.0:F1} s " +
                                                        $"-- that is slow enough to look like a hang; run with --debug");
                            frames.CommitSend(OpCode.Observation, obsBytesLen);
                        }
                        else
                        {
                            env.Reset(observations);
                            double resetMs = (Stopwatch.GetTimestamp() - resetStart) * 1000.0 / Stopwatch.Frequency;
                            if (opts.Debug)
                                Console.Error.WriteLine($"[neural-host] reset {resets} ok in {resetMs:F0} ms");
                            else if (resetMs > 3000)
                                Console.Error.WriteLine($"[neural-host] reset {resets} took {resetMs / 1000.0:F1} s " +
                                                        $"-- that is slow enough to look like a hang; run with --debug");
                            frames.Write(OpCode.Observation, AsBytes(observations));
                        }
                        break;
                    }

                    case OpCode.Step:
                    {
                        if (env is null) { SendError(frames, "step before hello"); return 2; }
                        int expect = actions.Length * sizeof(float);
                        if (body.Length != expect)
                        {
                            SendError(frames, $"step payload is {body.Length} bytes, expected {expect}");
                            return 2;
                        }
                        stepCount++;
                        if (opts.Debug && stepCount % 100 == 0)
                            Console.Error.WriteLine($"[neural-host] step {stepCount}");

                        // Zero-copy wire path on little-endian hosts: decode actions straight from the read buffer
                        // and write observations/rewards/dones/truncated directly into the 8-byte aligned send buffer,
                        // eliminating ~64 KB of redundant copies per step while emitting byte-identical frames.
                        int obsBytesLen = agents * obsSize * sizeof(float);
                        int rewBytesLen = agents * sizeof(float);
                        int supTrailerLen = GetStepResultSupervisionTrailerLength(env);
                        int stepPayloadLen = obsBytesLen + rewBytesLen + agents + agents + 17 + supTrailerLen;
                        Span<byte> dst = frames.ReserveSendPayload(stepPayloadLen);

                        int off;
                        if (BitConverter.IsLittleEndian)
                        {
                            ReadOnlySpan<float> actSpan = MemoryMarshal.Cast<byte, float>(body);
                            Span<float> obsSpan = MemoryMarshal.Cast<byte, float>(dst.Slice(0, obsBytesLen));
                            Span<float> rewSpan = MemoryMarshal.Cast<byte, float>(dst.Slice(obsBytesLen, rewBytesLen));
                            Span<byte> doneSpan = dst.Slice(obsBytesLen + rewBytesLen, agents);
                            Span<byte> truncSpan = dst.Slice(obsBytesLen + rewBytesLen + agents, agents);
                            env.Step(actSpan, obsSpan, rewSpan, doneSpan, truncSpan);
                            off = obsBytesLen + rewBytesLen + agents + agents;
                        }
                        else
                        {
                            CopyToFloats(body, actions);
                            env.Step(actions, observations, rewards, dones, truncated);
                            ReadOnlySpan<byte> obsBytes = AsBytes(observations);
                            ReadOnlySpan<byte> rewBytes = AsBytes(rewards);
                            off = 0;
                            obsBytes.CopyTo(dst[off..]); off += obsBytes.Length;
                            rewBytes.CopyTo(dst[off..]); off += rewBytes.Length;
                            dones.CopyTo(dst[off..]); off += dones.Length;
                            truncated.CopyTo(dst[off..]); off += truncated.Length;
                        }

                        bool episodeOver = env.AllDone();
                        dst[off++] = (byte)(episodeOver ? 1 : 0);
                        (int arrived, int completed, float meanTime, float meanRemaining) =
                            episodeOver ? env.DetailedEpisodeSummary() : (0, 0, 0f, 0f);
                        BinaryPrimitives.WriteInt32LittleEndian(dst[off..(off + 4)], arrived); off += 4;
                        BinaryPrimitives.WriteSingleLittleEndian(dst[off..(off + 4)], meanTime); off += 4;
                        BinaryPrimitives.WriteSingleLittleEndian(dst[off..(off + 4)], meanRemaining); off += 4;
                        BinaryPrimitives.WriteInt32LittleEndian(dst[off..(off + 4)], completed); off += 4;
                        if (supTrailerLen > 0)
                            off += WriteStepResultSupervisionTrailer(env, dst[off..]);

                        frames.CommitSend(OpCode.StepResult, stepPayloadLen);
                        break;
                    }

                    case OpCode.SetStage:
                    {
                        if (env is null || cfg is null) { SendError(frames, "setstage before hello"); return 2; }
                        if (body.Length < 4) { SendError(frames, "setstage payload too short"); return 2; }
                        int stageNum = BinaryPrimitives.ReadInt32LittleEndian(body);
                        if (stageNum < 1 || stageNum > 19)
                        {
                            SendError(frames, $"invalid stage {stageNum} (expected 1..19)");
                            return 2;
                        }
                        var nextStage = (CourseGenerator.Stage)stageNum;
                        if (TrainingEnv.StageUsesRealMaps(nextStage) && string.IsNullOrWhiteSpace(cfg.DataRoot))
                        {
                            SendError(frames,
                                $"stage {nextStage} requires real map data (--data / DataRoot), refusing silent generated fallback");
                            return 2;
                        }
                        if (TrainingEnv.IsObjectiveStage(nextStage) && cfg.Agents != 1)
                        {
                            SendError(frames, TrainingEnv.SingleLearnerObjectiveStageError);
                            return 2;
                        }
                        env.SetStage(nextStage);
                        Console.Error.WriteLine($"[neural-host] stage -> {nextStage} ({stageNum})");
                        break;
                    }

                    case OpCode.Close:
                        env?.Shutdown();
                        Console.Error.WriteLine("[neural-host] trainer closed");
                        return 0;

                    default:
                        SendError(frames, $"unexpected opcode {op}");
                        return 2;
                }
            }
        }
        catch (IOException e)
        {
            Console.Error.WriteLine($"[neural-host] connection lost: {e.Message}");
            return 1;
        }
        catch (InvalidDataException e)
        {
            Console.Error.WriteLine($"[neural-host] bad frame: {e.Message}");
            return 2;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[neural-host] {e.GetType().Name}: {e.Message}");
            Console.Error.WriteLine(e.StackTrace);
            try { frames.Write(OpCode.Error, Encoding.UTF8.GetBytes($"{e.GetType().Name}: {e.Message}")); }
            catch (IOException) { }
            return 3;
        }
        finally
        {
            env?.Shutdown();
        }

        return 0;
    }

    // =============================================================================================
    // benchmark
    // =============================================================================================

    private static int RunBenchmark(Options opts)
    {
        InstallHeadlessNoopSinks();

        bool focusedMovement = opts.Stage is 7 or 8;
        var stage = (CourseGenerator.Stage)opts.Stage;
        if ((opts.StrictMaps || stage == CourseGenerator.Stage.FastCaptureAndCamera) && TrainingEnv.StageUsesRealMaps(stage) && string.IsNullOrWhiteSpace(opts.DataRoot))
        {
            Console.Error.WriteLine(
                $"[bench] ERROR: stage {stage} requires real map data, but --data is empty");
            return 2;
        }

        int maxSteps = opts.MaxStepsExplicit
            ? opts.MaxSteps
            : (opts.Stage is 10 or 11 or 15 ? 1800 : opts.MaxSteps);

        var cfg = new TrainingEnv.Config
        {
            Agents = opts.Agents,
            TicksPerStep = opts.TicksPerStep,
            MaxSteps = maxSteps,
            StuckReport = opts.StuckReport,
            CourseFilters = opts.CourseFilters,
            Stage = stage,
            Seed = opts.Seed,
            TraceFan = !opts.NoTraceFan,
            DataRoot = opts.DataRoot,
            MapList = opts.MapList,
            AllowHeldOutForEvalOnly = opts.EvalHeldOut,
            BenchMode = true,
            RecordEpisodes = opts.EpisodeJsonPath is not null,
            WeaponChance = opts.Stage <= 2 || focusedMovement ? 0f : 1f,
            PermitFlipChance = opts.Stage <= 3 || focusedMovement || opts.Stage >= 9 ? 0f : 0.35f,
            AimConstraintChance = opts.Stage <= 2 || focusedMovement || opts.Stage >= 9 ? 0f : 0.4f,
        };
        PolicyNetwork? loadedPolicy = null;
        PolicyNetwork? benchPolicy = null;
        PolicyNetwork.Scratch[]? benchScratches = null;
        float[]? benchLogits = null;

        if (opts.PolicyPath is not null)
        {
            PolicyNetwork? net = PolicyNetwork.Load(opts.PolicyPath, out string? err);
            if (net is null)
            {
                Console.Error.WriteLine($"[bench] cannot load {opts.PolicyPath}: {err}");
                return 1;
            }
            if (!NeuralLayoutDescriptor.IsSupportedPolicyShape(net))
            {
                Console.Error.WriteLine($"[bench] {opts.PolicyPath} is {net.InputSize}x{net.OutputSize} (fp 0x{net.LayoutFingerprint:x16}), " +
                                        $"this build supports {NeuralObservation.Size}x{ActionSpace.Size}, {NeuralObservation.V2Size}x{ActionSpace.Size}, or legacy {NeuralObservation.LegacySize}x{ActionSpace.Size}");
                return 1;
            }
            loadedPolicy = net;
            if (opts.PolicyExternal)
            {
                benchPolicy = net;
                benchScratches = new PolicyNetwork.Scratch[cfg.Agents];
                for (int i = 0; i < cfg.Agents; i++)
                    benchScratches[i] = new PolicyNetwork.Scratch(net);
                benchLogits = new float[ActionSpace.Size];
            }
            Console.Error.WriteLine($"[bench] policy '{net.Label}' ({net.ParameterCount:N0} parameters)" +
                                    (net.IsRecurrent ? $" v2 GRU({net.GruHiddenSize})" : "") +
                                    (opts.PolicyExternal ? " via the EXTERNAL action path" : " in-locomotor"));
        }

        // Default bench obs width to the loaded policy's exact InputSize (322, 576, or 608) unless
        // --obs-size was explicitly specified (in which case it must cover loadedPolicy.InputSize).
        int obsSize = opts.ObsSizeExplicit
            ? opts.ObsSize
            : (loadedPolicy is not null ? loadedPolicy.InputSize : NeuralObservation.Size);
        if (loadedPolicy is not null && obsSize < loadedPolicy.InputSize)
        {
            Console.Error.WriteLine($"[bench] ERROR: --obs-size {obsSize} is smaller than policy input size {loadedPolicy.InputSize}");
            return 2;
        }
        cfg.ObsSize = obsSize;
        var observations = new float[cfg.Agents * obsSize];
        var rewards = new float[cfg.Agents];
        var dones = new byte[cfg.Agents];
        var truncated = new byte[cfg.Agents];
        var actions = new float[cfg.Agents * ActionEncoding.Size];

        Console.Error.WriteLine($"[bench] stage {cfg.Stage}, {cfg.Agents} agents, {cfg.TicksPerStep} ticks/step, " +
                                $"trace fan {(cfg.TraceFan ? "on" : "off")}, obs {obsSize}, " +
                                $"actions {(opts.PolicyPath is not null ? "POLICY" : opts.Scripted ? "SCRIPTED forward" : "random")}, " +
                                $"frame {(NeuralLocomotor.UseCorridorFrame ? "CORRIDOR" : "target")}" +
                                (opts.EvalHeldOut ? ", HELD-OUT EVAL MAPS" : ""));

        // Wave 15 §3 Paired benchmark correction: perform JIT/first-touch warm-up inside a DISPOSABLE
        // environment so policy-dependent warm-up completions can never advance the measured env's RNG
        // or map deck. Reset SpawnSystem and recreate the measured TrainingEnv with the exact original seed.
        {
            var warmupCfg = new TrainingEnv.Config
            {
                Agents = cfg.Agents,
                TicksPerStep = cfg.TicksPerStep,
                MaxSteps = cfg.MaxSteps,
                StuckReport = false,
                CourseFilters = cfg.CourseFilters,
                Stage = cfg.Stage,
                Seed = cfg.Seed,
                TraceFan = cfg.TraceFan,
                DataRoot = cfg.DataRoot,
                MapList = cfg.MapList,
                AllowHeldOutForEvalOnly = cfg.AllowHeldOutForEvalOnly,
                BenchMode = true,
                RecordEpisodes = false,
                WeaponChance = cfg.WeaponChance,
                PermitFlipChance = cfg.PermitFlipChance,
                AimConstraintChance = cfg.AimConstraintChance,
                ObsSize = cfg.ObsSize,
            };
            var warmupEnv = new TrainingEnv(warmupCfg) { Log = m => Console.Error.WriteLine(m) };
            if (loadedPolicy is not null && !opts.PolicyExternal)
                warmupEnv.SetEvalPolicy(loadedPolicy);
            var warmupRng = new Random(opts.Seed);
            warmupEnv.Reset(observations);
            if (benchScratches is not null) ResetAllScratches(benchScratches);
            for (int i = 0; i < 60; i++)
            {
                if (benchPolicy is not null) PolicyActions(benchPolicy, benchScratches!, benchLogits!, observations, actions, warmupEnv, cfg.Agents);
                else if (opts.Scripted) ForwardActions(actions, cfg.Agents, i);
                else RandomActions(warmupRng, actions, cfg.Agents);
                warmupEnv.Step(actions, observations, rewards, dones, truncated);
                if (benchScratches is not null) ResetDoneScratches(benchScratches, dones, truncated);
                if (warmupEnv.AllDone())
                {
                    warmupEnv.Reset(observations);
                    if (benchScratches is not null) ResetAllScratches(benchScratches);
                }
            }
            warmupEnv.Shutdown();
        }

        // Fresh deterministic streams + clean measured TrainingEnv starting at episode 0.
        SpawnSystem.Reseed(0x5EED);
        var rng = new Random(opts.Seed);
        var env = new TrainingEnv(cfg) { Log = m => Console.Error.WriteLine(m) };
        if (loadedPolicy is not null && !opts.PolicyExternal)
            env.SetEvalPolicy(loadedPolicy);
        env.Reset(observations);
        if (benchScratches is not null) ResetAllScratches(benchScratches);
        env.ClearTelemetry();

        var sw = Stopwatch.StartNew();
        int steps = 0, episodes = 0, resets = 0, arrivedTotal = 0, agentEpisodes = 0;
        double resetMsTotal = 0;
        double rewardSum = 0, remainingSum = 0, arrivalSecondsTotal = 0;
        int[] bucketArrived = new int[TrainingEnv.RouteBuckets.Length];
        int[] bucketAttempts = new int[TrainingEnv.RouteBuckets.Length];
        var obsSamples = new List<float[]>();
        int outArrived = 0, outDied = 0, outFell = 0, outTimedOut = 0;
        double completedRewardSum = 0;
        TrainingEnv.TelemetrySnapshot? completedTel = null;

        while (opts.BenchEpisodes > 0 ? episodes < opts.BenchEpisodes && steps < opts.BenchSteps
                                      : steps < opts.BenchSteps)
        {
            if (benchPolicy is not null) PolicyActions(benchPolicy, benchScratches!, benchLogits!, observations, actions, env, cfg.Agents);
            else if (opts.Scripted) ForwardActions(actions, cfg.Agents, steps);
            else RandomActions(rng, actions, cfg.Agents);
            env.Step(actions, observations, rewards, dones, truncated);
            if (benchScratches is not null) ResetDoneScratches(benchScratches, dones, truncated);
            for (int i = 0; i < rewards.Length; i++) rewardSum += rewards[i];
            steps++;

            if (steps == 1 || steps % 250 == 0)
                Console.Error.WriteLine($"[progress] steps {steps}/{opts.BenchSteps} episodes {episodes}/{opts.BenchEpisodes}");
            if (steps % 17 == 0 && obsSamples.Count < 4000)
                obsSamples.Add(observations[..obsSize].ToArray());

            // O6: Only invoke forcing GC.Collect / LiveRetiredWorlds() in --bench when --debug is set.
            if (opts.Debug && steps % 2000 == 0)
            {
                using var proc = Process.GetCurrentProcess();
                Console.Error.WriteLine(
                    $"[mem] step {steps,6}  managed {GC.GetTotalMemory(false) / (1024 * 1024),5} MB  " +
                    $"rss {proc.WorkingSet64 / (1024 * 1024),5} MB  " +
                    $"gen0 {GC.CollectionCount(0)} gen1 {GC.CollectionCount(1)} gen2 {GC.CollectionCount(2)}  " +
                    $"retiredWorldsAlive {env.LiveRetiredWorlds()}");
            }
            if (opts.Debug && steps % 60 == 0)
                Console.Error.WriteLine($"[dbg {steps,5}] {env.DebugAgent0()}");
            if (env.AllDone())
            {
                (int arrived, int completed, float meanTime, float meanRemaining) = env.DetailedEpisodeSummary();
                arrivedTotal += arrived;
                agentEpisodes += completed;
                arrivalSecondsTotal += meanTime * arrived;
                remainingSum += meanRemaining;
                (int[] bArr, int[] bAtt) = env.ArrivalByRouteLength();
                for (int b = 0; b < bArr.Length; b++) { bucketArrived[b] += bArr[b]; bucketAttempts[b] += bAtt[b]; }
                (int oa, int od, int of, int ot) = env.OutcomeCounts();
                outArrived += oa; outDied += od; outFell += of; outTimedOut += ot;
                if (episodes < 6)
                    Console.Error.WriteLine($"[bench] episode {episodes}: {arrived}/{completed} arrived, " +
                                            $"mean arrival {meanTime:F1}s, mean distance left {meanRemaining:F0} qu");
                episodes++;
                completedRewardSum = rewardSum;
                completedTel = env.GetTelemetry();
                Console.Error.WriteLine($"[progress] steps {steps}/{opts.BenchSteps} episodes {episodes}/{opts.BenchEpisodes}");

                // Stop immediately once requested episodes (or step budget) finish so no trailing reset
                // or unfinished episode tail leaks into paired event counters.
                if ((opts.BenchEpisodes > 0 && episodes >= opts.BenchEpisodes) || steps >= opts.BenchSteps)
                    break;

                long _rs = Stopwatch.GetTimestamp();
                env.Reset(observations);
                if (benchScratches is not null) ResetAllScratches(benchScratches);
                resetMsTotal += (Stopwatch.GetTimestamp() - _rs) * 1000.0 / Stopwatch.Frequency;
                resets++;
            }
        }
        sw.Stop();

        double sec = sw.Elapsed.TotalSeconds;
        double stepsPerSec = steps / sec;
        double agentStepsPerSec = stepsPerSec * cfg.Agents;
        double simSecondsPerSec = stepsPerSec * cfg.TicksPerStep * env.TickSeconds;

        Console.Error.WriteLine("[bench] observation sections (stddev across samples, and share of exact zeros):");
        (string Name, int Off, int Len)[] sections =
        {
            ("proprio",   NeuralObservation.OffProprio,     NeuralObservation.ProprioFloats),
            ("weapon",    NeuralObservation.OffWeapon,      NeuralObservation.WeaponFloats),
            ("goal",      NeuralObservation.OffGoal,        NeuralObservation.GoalFloats),
            ("aim",       NeuralObservation.OffAim,         NeuralObservation.AimFloats),
            ("history",   NeuralObservation.OffHistory,     NeuralObservation.HistoryFloats),
            ("prevAct",   NeuralObservation.OffPrevAction,  NeuralObservation.PrevActionFloats),
            ("navfield",  NeuralObservation.OffNavField,    NavField.ProbeFloats),
            ("navUp",     NeuralObservation.OffNavFieldUp,  NavField.UpperProbeFloats),
            ("route",     NeuralObservation.OffRoute,       NeuralObservation.RouteFloats),
            ("features",  NeuralObservation.OffFeatures,    MapFeatures.ObservationFloats),
            ("traceFan",  NeuralObservation.OffTraceFan,    NeuralObservation.TraceFanFloats),
            ("orient",    NeuralObservation.OffOrientation, NeuralObservation.OrientationFloats),
            ("physEx",    NeuralObservation.OffPhysExtra,   NeuralObservation.PhysExtraFloats),
            ("tact",      NeuralObservation.OffTactical,    NeuralObservation.TacticalFloats),
            ("patch",     NeuralObservation.OffPatch,       NeuralObservation.PatchFloats),
            ("ribExtra",  NeuralObservation.OffRibbonExtra, NeuralObservation.RibbonExtraFloats),
            ("context",   NeuralObservation.OffContext,     NeuralObservation.ContextFloats),
            ("landing",   NeuralObservation.OffLanding,     NeuralObservation.LandingFloats),
        };
        foreach ((string name, int off, int len) in sections)
        {
            if (off >= obsSize) continue;
            double sum = 0, sumSq = 0, zeros = 0;
            long n = 0;
            for (int s = 0; s < obsSamples.Count; s++)
            {
                float[] o = obsSamples[s];
                for (int k = off; k < off + len && k < o.Length; k++)
                {
                    sum += o[k]; sumSq += (double)o[k] * o[k];
                    if (o[k] == 0f) zeros++;
                    n++;
                }
            }
            if (n == 0) continue;
            double mean = sum / n;
            double sd = Math.Sqrt(Math.Max(0, sumSq / n - mean * mean));
            Console.Error.WriteLine($"[bench]   {name,-9} sd {sd,8:F4}  zeros {100.0 * zeros / n,5:F1}%");
        }

        {
            int rawTot = outArrived + outDied + outFell + outTimedOut;
            int tot = Math.Max(1, rawTot);
            Console.Error.WriteLine($"[bench] outcomes: arrived {100.0 * outArrived / tot:F1}%  " +
                                    $"died {100.0 * outDied / tot:F1}%  fell {100.0 * outFell / tot:F1}%  " +
                                    $"timed out {100.0 * outTimedOut / tot:F1}%  " +
                                    $"(counts: arrived={outArrived} died={outDied} fell={outFell} timed_out={outTimedOut} total={rawTot})");
        }
        Console.Error.WriteLine("[bench] arrival by route length:");
        for (int b = 0; b < bucketAttempts.Length; b++)
        {
            if (bucketAttempts[b] == 0) continue;
            string lo = b == 0 ? "0" : $"{TrainingEnv.RouteBuckets[b - 1]:F0}";
            string hi = float.IsInfinity(TrainingEnv.RouteBuckets[b]) ? "inf" : $"{TrainingEnv.RouteBuckets[b]:F0}";
            Console.Error.WriteLine($"[bench]   {lo,5}-{hi,-5} qu  {bucketArrived[b],5}/{bucketAttempts[b],-5} " +
                                    $"{100.0 * bucketArrived[b] / bucketAttempts[b],5:F1}%");
        }

        Console.WriteLine($"steps          {steps}");
        Console.WriteLine($"episodes       {episodes}");
        Console.WriteLine($"wall seconds   {sec:F2}");
        Console.WriteLine($"  of which:    {resetMsTotal / 1000.0:F2} s in {resets} resets " +
                          $"({resetMsTotal / Math.Max(1, resets):F1} ms each), " +
                          $"{sec - resetMsTotal / 1000.0:F2} s stepping");
        Console.WriteLine($"steps/s        {stepsPerSec:F0}");
        Console.WriteLine($"agent-steps/s  {agentStepsPerSec:F0}");
        Console.WriteLine($"realtime x     {simSecondsPerSec:F1}");
        Console.WriteLine($"cadence        {env.CadenceConsumptions} ok, {env.CadenceMismatches} mismatches");
        double reportRewardSum = (opts.BenchEpisodes > 0 && episodes > 0) ? completedRewardSum : rewardSum;
        Console.WriteLine($"mean reward    {rewardSum / Math.Max(1, steps * cfg.Agents):F4}");
        Console.WriteLine($"mean return    {reportRewardSum / Math.Max(1, agentEpisodes):F3} per agent-episode");
        Console.WriteLine($"arrival rate   {arrivedTotal / (double)Math.Max(1, agentEpisodes):P1} " +
                          $"({arrivedTotal}/{agentEpisodes} agent-episodes)");
        Console.WriteLine($"arrival time   {arrivalSecondsTotal / Math.Max(1, arrivedTotal):F3} s mean among arrivals");
        Console.WriteLine($"distance left  {remainingSum / Math.Max(1, episodes):F0} qu mean at episode end");

        TrainingEnv.TelemetrySnapshot tel = (opts.BenchEpisodes > 0 && completedTel.HasValue)
            ? completedTel.Value
            : env.GetTelemetry();
        static string FmtOrNa(double val, string fmt)
            => double.IsFinite(val) ? val.ToString(fmt, CultureInfo.InvariantCulture) : "NA";
        Console.WriteLine($"[bench] smoothness: dwell_takeoffs={tel.DwellTakeoffs} dwell_s={tel.DwellSeconds:F1} " +
                          $"dwell_p95_spd={tel.DwellSpeedP95:F1} ang_jerk_p95={tel.AngularJerkP95:F0} " +
                          $"move_rev_per_s={tel.MoveReversalsPerSec:F2} guard_suppressed={tel.GuardSuppressedCount} " +
                          $"guard_engaged_thinks={tel.GuardEngagedThinks}");
        Console.WriteLine($"[bench] camera: pitch_up60_pct={FmtOrNa(tel.PitchUp60Pct, "F2")} " +
                          $"pitch_down60_pct={FmtOrNa(tel.PitchDown60Pct, "F2")} " +
                          $"gaze_slip_p50={FmtOrNa(tel.GazeSlipP50, "F1")} " +
                          $"gaze_slip_p90={FmtOrNa(tel.GazeSlipP90, "F1")} " +
                          $"spin360_per_min={FmtOrNa(tel.Spin360PerMin, "F2")} " +
                          $"yaw_rate_p95={FmtOrNa(tel.YawRateP95, "F1")} " +
                          $"ticks={tel.CameraTicks} gaze_ticks={tel.GazeTicks}");
        Console.WriteLine($"[bench] speed: xy_speed_mean={FmtOrNa(tel.XySpeedMean, "F1")} " +
                          $"xy_speed_p90={FmtOrNa(tel.XySpeedP90, "F1")} " +
                          $"friction_ticks_per_hop={FmtOrNa(tel.FrictionTicksPerHop, "F2")} " +
                          $"zero_loss_hop_pct={FmtOrNa(tel.ZeroLossHopPct, "F1")} " +
                          $"hops={tel.HopCount}");
        Console.WriteLine($"[bench] traversal: pct_pitch_extreme={FmtOrNa(tel.PctPitchExtreme, "F2")} " +
                          $"yaw_jerk_deg_s2={FmtOrNa(tel.YawJerkDegS2, "F1")} " +
                          $"yaw_jerk_deg_s3={FmtOrNa(tel.YawJerkDegS3, "F1")} " +
                          $"yaw_accel_p99={FmtOrNa(tel.YawAccelP99, "F1")} " +
                          $"ord_speed_mean={FmtOrNa(tel.OrdSpeedMean, "F1")} " +
                          $"ord_speed_p90={FmtOrNa(tel.OrdSpeedP90, "F1")} " +
                          $"strafe_accel_eff={FmtOrNa(tel.StrafeAccelEff, "F3")} " +
                          $"recovery_events={tel.RecoveryEvents} " +
                          $"recovery_max_s={tel.RecoveryMaxSeconds:F3} " +
                          $"recovery_exceeded_075={tel.RecoveryExceeded075}");
        Console.WriteLine($"[bench] all_extreme_pitch_pct={tel.AllExtremePitchPct:F3} " +
            $"unprovoked_sky_pct={tel.UnprovokedSkyPct:F3} all_spin_360_per_min={tel.Spin360PerMin:F3} " +
            $"all_yaw_rev_per_s={tel.AllYawReversalsPerSecond:F3} all_pitch_rev_per_s={tel.AllPitchReversalsPerSecond:F3} " +
            $"all_yaw_jerk_rms={tel.AllYawJerkRms:F1} all_pitch_jerk_rms={tel.AllPitchJerkRms:F1}");
        if (opts.Stage == 9 || tel.CombatShotsFired > 0)
            Console.WriteLine($"[bench] combat: shots={tel.CombatShotsFired} hits={tel.CombatHits} dmg={tel.CombatDamageDealt:F1}");
        if (opts.Stage is 10 or 15)
            Console.WriteLine($"[bench] ctf: pickups={tel.CtfPickups} captures={tel.CtfCaptures} mean_capture_s={tel.MeanCaptureSeconds:F3}");
        if (opts.Stage == 11)
            Console.WriteLine(FormatCircuitsBenchLine(in tel));
        if (opts.Stage == 12)
            Console.WriteLine($"[bench] hold: dwell_completions={tel.DwellCompletions} dwell_takeoffs={tel.DwellTakeoffs} " +
                              $"dwell_commanded_jumps={tel.DwellCommandedJumps} dwell_contact_losses={tel.DwellContactLosses} " +
                              $"dwell_p95_spd={tel.DwellSpeedP95:F1} guard_suppressed={tel.GuardSuppressedCount} " +
                              $"guard_engaged_thinks={tel.GuardEngagedThinks} guard_early_brakes={tel.GuardEarlyBrakes}");
        if (env.CourseFilterStats is { } filters) Console.WriteLine(filters);
        if (opts.EpisodeJsonPath is not null)
            WriteEpisodeJson(opts.EpisodeJsonPath, opts, env, in tel);
        return 0;
    }

    /// <summary>Format the Stage 11 <c>[bench] circuits:</c> summary line, preserving 1-decimal display retention alongside exact round-trip <c>retention_sum</c>.</summary>
    public static string FormatCircuitsBenchLine(in TrainingEnv.TelemetrySnapshot tel)
        => $"[bench] circuits: checkpoints={tel.CircuitCheckpoints} full_circuits={tel.CircuitCompletions} " +
           $"ckpt_speed_retention={tel.CheckpointSpeedRetention * 100f:F1}% " +
           $"retention_samples={tel.CheckpointSpeedRetentionSamples} " +
           $"retention_sum={tel.CheckpointSpeedRetentionSum.ToString("R", CultureInfo.InvariantCulture)}";

    private static void WriteEpisodeJson(string path, Options opts, TrainingEnv env, in TrainingEnv.TelemetrySnapshot tel)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        IReadOnlyList<TrainingEnv.EpisodeTelemetryRecord> recs = env.CompletedEpisodes;
        var episodes = new object[recs.Count];
        for (int i = 0; i < recs.Count; i++)
        {
            TrainingEnv.EpisodeTelemetryRecord r = recs[i];
            episodes[i] = new
            {
                episode_id = r.EpisodeId,
                episode_index = r.EpisodeIndex,
                agent_id = r.AgentId,
                scenario_id = r.ScenarioId,
                occurrence_index = r.OccurrenceIndex,
                pair_key = r.PairKey,
                opening_obs_sha256 = r.OpeningObsSha256,
                map = r.Map,
                stage = r.Stage,
                outcome = r.Outcome,
                outcome_code = r.OutcomeCode,
                decisions = r.Decisions,
                death_type = r.DeathType,
                death_subtype = r.DeathSubtype,
                inflictor = r.Inflictor,
                attacker = r.Attacker,
                active_leg = r.ActiveLeg,
                total_legs = r.TotalLegs,
                phase = r.Phase,
                closest_distance = r.ClosestDistance,
                final_pos = new[] { r.FinalPosX, r.FinalPosY, r.FinalPosZ },
                target = new[] { r.TargetX, r.TargetY, r.TargetZ },
                dwell_takeoffs = r.DwellTakeoffs,
                dwell_commanded_jumps = r.DwellCommandedJumps,
                dwell_contact_losses = r.DwellContactLosses,
                early_brakes = r.EarlyBrakes,
                recovery = new
                {
                    detour_decisions = r.DetourDecisions,
                    tier1_triggers = r.Tier1Triggers,
                    tier2_triggers = r.Tier2Triggers,
                    breadcrumb_backtracks = r.BreadcrumbBacktracks,
                    span_loop_detections = r.SpanLoopDetections,
                    edge_bans = r.EdgeBans,
                    unreachable_recoveries = r.UnreachableRecoveries,
                },
            };
        }

        TrainingEnv.RawTelemetryExport rawTel = env.GetRawTelemetry();
        var payload = new
        {
            stage = ((CourseGenerator.Stage)opts.Stage).ToString(),
            stage_id = opts.Stage,
            seed = opts.Seed,
            agents = opts.Agents,
            ticks_per_step = opts.TicksPerStep,
            tick_seconds = env.TickSeconds,
            policy = opts.PolicyPath,
            checkpoint_speed_retention = tel.CheckpointSpeedRetention,
            checkpoint_speed_retention_samples = tel.CheckpointSpeedRetentionSamples,
            checkpoint_speed_retention_sum = tel.CheckpointSpeedRetentionSum,
            mean_capture_s = tel.MeanCaptureSeconds,
            all_extreme_pitch_pct = tel.AllExtremePitchPct,
            unprovoked_sky_pct = tel.UnprovokedSkyPct,
            all_spin_360_per_min = rawTel.CameraAll.Spin360Count * 60.0 / Math.Max(1e-6, rawTel.CameraAll.EligibleSeconds),
            all_yaw_rev_per_s = tel.AllYawReversalsPerSecond,
            all_pitch_rev_per_s = tel.AllPitchReversalsPerSecond,
            all_yaw_jerk_rms = tel.AllYawJerkRms,
            all_pitch_jerk_rms = tel.AllPitchJerkRms,
            telemetry_raw = rawTel,
            episodes,
        };

        var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(path, JsonSerializer.Serialize(payload, jsonOpts) + "\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void ResetAllScratches(PolicyNetwork.Scratch[] scratches)
    {
        for (int i = 0; i < scratches.Length; i++)
            scratches[i].Reset();
    }

    private static void ResetDoneScratches(PolicyNetwork.Scratch[] scratches, ReadOnlySpan<byte> dones, ReadOnlySpan<byte> truncated)
    {
        for (int i = 0; i < scratches.Length; i++)
            if (dones[i] != 0 || truncated[i] != 0)
                scratches[i].Reset();
    }

    private static void PolicyActions(PolicyNetwork net, PolicyNetwork.Scratch[] scratches, float[] logits,
        float[] observations, float[] actions, TrainingEnv env, int agents)
    {
        int obsSize = env.ActiveObservationSize;
        Span<bool> weaponReady = stackalloc bool[NeuralObservation.MovementWeapons.Length];
        for (int i = 0; i < agents; i++)
        {
            int o = i * ActionEncoding.Size;
            if (env.IsAgentDone(i))
            {
                actions.AsSpan(o, ActionEncoding.Size).Clear();
                continue;
            }
            ReadOnlySpan<float> obs = observations.AsSpan(i * obsSize, obsSize);
            net.Evaluate(obs[..net.InputSize], scratches[i], logits);
            for (int wi = 0; wi < weaponReady.Length; wi++)
                weaponReady[wi] = obs[NeuralObservation.OffWeapon + 8 + wi] > 0.5f;
            bool weaponAllowed = obs[NeuralObservation.OffWeapon + 11] > 0.5f;
            NeuralAction a = ActionSpace.Decode(logits, weaponAllowed, weaponReady);
            actions[o + 0] = MoveIndexOf(a);
            actions[o + 1] = a.Jump ? 1f : 0f;
            actions[o + 2] = a.Crouch ? 1f : 0f;
            actions[o + 3] = a.Attack1 ? 1f : 0f;
            actions[o + 4] = a.Attack2 ? 1f : 0f;
            actions[o + 5] = a.WeaponSelect + 1;
            actions[o + 6] = a.YawDelta / NeuralAction.MaxYawRate;
            actions[o + 7] = a.PitchDelta / NeuralAction.MaxPitchRate;
        }
    }

    private static int MoveIndexOf(in NeuralAction a)
    {
        for (int i = 0; i < ActionEncoding.MoveTable.Length; i++)
        {
            (float f, float r) = ActionEncoding.MoveTable[i];
            if (MathF.Abs(f - a.MoveForward) < 1e-3f && MathF.Abs(r - a.MoveRight) < 1e-3f) return i;
        }
        return 0;
    }

    private static void RandomActions(Random rng, float[] actions, int agents)
    {
        for (int i = 0; i < agents; i++)
        {
            int o = i * ActionEncoding.Size;
            actions[o + 0] = rng.Next(0, 9);
            actions[o + 1] = rng.Next(0, 2);
            actions[o + 2] = 0f;
            actions[o + 3] = rng.NextDouble() < 0.05 ? 1f : 0f;
            actions[o + 4] = 0f;
            actions[o + 5] = rng.Next(0, 4);
            actions[o + 6] = (float)(rng.NextDouble() * 2.0 - 1.0);
            actions[o + 7] = (float)(rng.NextDouble() * 0.4 - 0.2);
        }
    }

    private static void ForwardActions(float[] actions, int agents, int step)
    {
        float jump = step % 8 == 0 ? 1f : 0f;
        for (int i = 0; i < agents; i++)
        {
            int o = i * ActionEncoding.Size;
            actions[o + 0] = 1f;
            actions[o + 1] = jump;
            actions[o + 2] = 0f;
            actions[o + 3] = 0f;
            actions[o + 4] = 0f;
            actions[o + 5] = 0f;
            actions[o + 6] = 0f;
            actions[o + 7] = 0f;
        }
    }

    // =============================================================================================
    // payload helpers
    // =============================================================================================

    private static TrainingEnv.Config ReadHello(ReadOnlySpan<byte> body, out int version)
    {
        version = BinaryPrimitives.ReadInt32LittleEndian(body);
        string dataRoot = ReadPrefixedString(body, 40, out int after);
        string mapList = ReadPrefixedString(body, after, out int afterMapList);
        int requestedObsSize = afterMapList + 4 <= body.Length
            ? BinaryPrimitives.ReadInt32LittleEndian(body[afterMapList..])
            : 0;
        return new TrainingEnv.Config
        {
            Agents = BinaryPrimitives.ReadInt32LittleEndian(body[4..]),
            TicksPerStep = BinaryPrimitives.ReadInt32LittleEndian(body[8..]),
            MaxSteps = BinaryPrimitives.ReadInt32LittleEndian(body[12..]),
            Stage = (CourseGenerator.Stage)BinaryPrimitives.ReadInt32LittleEndian(body[16..]),
            Seed = BinaryPrimitives.ReadInt32LittleEndian(body[20..]),
            WeaponChance = BinaryPrimitives.ReadSingleLittleEndian(body[24..]),
            PermitFlipChance = BinaryPrimitives.ReadSingleLittleEndian(body[28..]),
            AimConstraintChance = BinaryPrimitives.ReadSingleLittleEndian(body[32..]),
            TraceFan = BinaryPrimitives.ReadInt32LittleEndian(body[36..]) != 0,
            DataRoot = dataRoot,
            MapList = mapList,
            ObsSize = requestedObsSize,
        };
    }

    private static string ReadPrefixedString(ReadOnlySpan<byte> body, int offset, out int next)
    {
        if (offset + 2 > body.Length) { next = body.Length; return ""; }
        int len = BinaryPrimitives.ReadUInt16LittleEndian(body[offset..]);
        int start = offset + 2;
        if (start + len > body.Length) { next = body.Length; return ""; }
        next = start + len;
        return len == 0 ? "" : Encoding.UTF8.GetString(body.Slice(start, len));
    }

    private static void SendError(Frames frames, string message)
    {
        Console.Error.WriteLine($"[neural-host] error: {message}");
        frames.Write(OpCode.Error, Encoding.UTF8.GetBytes(message));
    }

    private static ReadOnlySpan<byte> AsBytes(float[] a)
        => MemoryMarshal.AsBytes(a.AsSpan());

    private static void CopyToFloats(ReadOnlySpan<byte> src, float[] dest)
        => src.CopyTo(MemoryMarshal.AsBytes(dest.AsSpan()));

    // =============================================================================================
    // CLI
    // =============================================================================================

    internal sealed class Options
    {
        public int Port;
        public string Bind = "";
        public int Agents = 8;
        public bool AgentsExplicit;
        public int TicksPerStep = 4;
        public int Stage = 1;
        public int Seed = 1;
        public int BenchSteps;
        public bool BenchExplicit;
        public int BenchEpisodes;
        public int MaxSteps = TrainingEnv.Config.DefaultMaxSteps;
        public bool MaxStepsExplicit;
        public bool StuckReport;
        public bool CourseFilters = true;
        public bool StrictMaps;
        public string? VerifyWeights;
        public string? ExportContractFixtureDir;
        public bool NoTraceFan;
        public bool Scripted;
        public bool Debug;
        public string? PolicyPath;
        public bool PolicyFlagged;
        public bool EvalPolicyFlagged;
        public bool PolicyExternal;
        public bool EvalHeldOut;
        public string? EpisodeJsonPath;
        public string DataRoot = "";
        public string MapList = "";
        public string FailureReplayDir = "";
        public int FailureReplayHost = -1;
        public string FailureReplayRunId = "";
        public int FailureReplayGeneration = 1;
        public bool FailureReplayGenerationExplicit;
        public bool ReplayCvarRequested;
        public int ObsSize;
        public bool ObsSizeExplicit;
        public List<string> UnknownArgs { get; } = new();
        public string? UnknownOption;
        public string? MissingValueOption;
        public bool ShowHelp;

        public bool Validate(out string? error)
        {
            error = null;
            if (UnknownOption is not null)
            {
                error = $"unknown option: {UnknownOption}";
                return false;
            }
            if (MissingValueOption is not null)
            {
                error = $"{MissingValueOption} requires a value";
                return false;
            }
            if (EvalPolicyFlagged && string.IsNullOrWhiteSpace(PolicyPath))
            {
                error = "--eval-policy requires PATH";
                return false;
            }
            if (PolicyFlagged && string.IsNullOrWhiteSpace(PolicyPath))
            {
                error = "--policy requires PATH";
                return false;
            }
            if ((EvalPolicyFlagged || !string.IsNullOrWhiteSpace(PolicyPath)) && BenchSteps <= 0)
            {
                error = "--policy / --eval-policy requires benchmark/evaluation mode (--bench N > 0; rejected in server/training mode)";
                return false;
            }
            if (ObsSizeExplicit && !NeuralLayoutDescriptor.IsSupportedInputSize(ObsSize))
            {
                error = $"unsupported --obs-size {ObsSize}; expected {NeuralObservation.LegacySize}, {NeuralObservation.V2Size}, or {NeuralObservation.Size}";
                return false;
            }
            if (TrainingEnv.IsObjectiveStage((CourseGenerator.Stage)Stage) && Agents != 1)
            {
                error = TrainingEnv.SingleLearnerObjectiveStageError;
                return false;
            }
            bool replayFlagged = !string.IsNullOrWhiteSpace(FailureReplayDir)
                || FailureReplayHost >= 0
                || !string.IsNullOrWhiteSpace(FailureReplayRunId)
                || FailureReplayGenerationExplicit
                || ReplayCvarRequested
                || (TrainingEnv.ExtraCvars.TryGetValue("bot_neural_failure_replay", out string? rVal)
                    && float.TryParse(rVal, NumberStyles.Float, CultureInfo.InvariantCulture, out float rf)
                    && rf != 0f);
            if (BenchSteps > 0 && replayFlagged)
            {
                error = "--bench cannot be combined with failure replay (--failure-replay-dir, --failure-replay-host, --failure-replay-run-id, --failure-replay-generation, or bot_neural_failure_replay!=0)";
                return false;
            }
            if (EvalHeldOut && replayFlagged)
            {
                error = "--eval-held-out cannot be combined with failure replay";
                return false;
            }
            if (replayFlagged && BenchSteps <= 0)
            {
                if (AgentsExplicit && Agents != 1)
                {
                    error = "failure replay requires --agents 1 (single learner per host)";
                    return false;
                }
                if (FailureReplayHost >= 0 && string.IsNullOrWhiteSpace(FailureReplayDir))
                {
                    error = "--failure-replay-host requires --failure-replay-dir PATH";
                    return false;
                }
            }
            if (EvalHeldOut)
            {
                if (BenchSteps <= 0)
                {
                    error = "--eval-held-out is ONLY permitted with --bench --policy (rejected in server/training mode)";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(PolicyPath))
                {
                    error = "--eval-held-out requires --policy PATH alongside --bench";
                    return false;
                }
                if (PolicyExternal)
                {
                    error = "--eval-held-out requires in-locomotor --bench --policy (cannot be combined with --policy-external)";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(DataRoot))
                {
                    error = "--eval-held-out requires --data DIR pointing to real-map content";
                    return false;
                }
                if (!TrainingEnv.StageUsesRealMaps((CourseGenerator.Stage)Stage))
                {
                    error = $"--eval-held-out requires a real-map stage (got {Stage})";
                    return false;
                }
            }
            return true;
        }

        public const string Usage = """
            va-neural-host — the reinforcement-learning environment host for neural bots.

              --port N        listen on 127.0.0.1:N (0 = pick one; the chosen port is printed to stdout)
              --agents N      agents in the world (default 8)
              --ticks N       sim ticks per policy step (default 4 = 16 Hz at 64 Hz tickrate)
              --stage N       curriculum stage 1-19 (flat, corridor, terrain, furniture, weapon-gaps,
                              real-maps, mandatory transits, trick jumps, combat-traversal, real-ctf,
                              waypoint-circuits, arrival-hold, pathfinding-gauntlet, objective-choice, fast-capture-and-camera,
                              speed-corridor, blaster-high-climb, devastator-void-save, crylink-speed-pull)
              --data DIR      content root for real-map stages (the directory holding maps/)
              --maps A,B,C    stage 6 map list; empty means every installed map. The held-out
                              eval split is removed either way, whatever this says (unless
                              --eval-held-out is passed with --bench --policy).
              --eval-held-out EVAL ONLY (requires --bench and --policy): benchmark trained policies
                              on the 8 held-out unseen maps (catharsis, fuse, afterslime, revving,
                              dreamscape_r1, monstrosity_a6, Lumia2, cupolaarena1). Rejected
                              in server/training mode.
              --strict-maps   fail loudly in --bench if a real-map stage has empty --data (always
                              enforced in server mode)
              --seed N        base RNG seed (default 1)
              --obs-size N    observation contract width: 322, 576, or 608 (default: 608 in server
                              mode, or the loaded --policy's exact InputSize in --bench)
              --bench N       no trainer: run N steps with random actions and report throughput
              --bench-episodes N
                              stop after N episodes instead of N steps (--bench then caps the run)
              --verify-weights PATH
                              load an exported policy (v1 or v2), time a forward pass, check SIMD
                              parity and allocations, and report whether this build can use it
              --export-contract-fixture DIR
                              export deterministic contract_fixture.{vxpw,json} (v1) and
                              contract_recurrent.{vxpw,json} (v2) for cross-language CI parity
              --no-tracefan   skip the per-think box sweeps (faster, and not what the live server does)
              --scripted      bench with a hold-forward policy instead of random actions
              --policy PATH   score an exported weight file on this stage's courses, run through
                              the same locomotor the live server uses (requires --bench)
              --eval-policy PATH
                              alias for benchmark policy evaluation (sets --policy PATH and defaults
                              --bench to 100000; never enters training server mode)
              --episode-json PATH
                              write per-episode structured JSON diagnostics after --bench finishes
              --failure-replay-dir PATH
                              training-only R4 per-host atomic mailbox directory (rejected with --bench)
              --failure-replay-host N
                              host index (0..N-1) for R4 mailbox directory (rejected with --bench)
              --failure-replay-run-id STRING
                              run identifier stamped on R4 outbox events (rejected with --bench)
              --failure-replay-generation INT
                              monotonic host generation stamped on R4 outbox events (rejected with --bench)
              --help

            The trainer normally launches these; it lives in github.com/VortexFPS/NeuralBotLab.
            """;

        public static Options Parse(string[] args, bool applyExtraCvars = true)
        {
            var o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string? PeekNext() => i + 1 < args.Length ? args[i + 1] : null;
                string? Next() => i + 1 < args.Length ? args[++i] : null;
                switch (a)
                {
                    case "--port": o.Port = ParseInt(Next(), 0); break;
                    case "--bind": o.Bind = Next() ?? ""; break;
                    case "--agents":
                        o.Agents = Math.Clamp(ParseInt(Next(), 8), 1, 64);
                        o.AgentsExplicit = true;
                        break;
                    case "--ticks": o.TicksPerStep = Math.Clamp(ParseInt(Next(), 4), 1, 32); break;
                    case "--stage": o.Stage = Math.Clamp(ParseInt(Next(), 1), 1, 19); break;
                    case "--data": o.DataRoot = Next() ?? ""; break;
                    case "--maps": o.MapList = Next() ?? ""; break;
                    case "--seed": o.Seed = ParseInt(Next(), 1); break;
                    case "--obs-size":
                        o.ObsSize = ParseInt(Next(), -1);
                        o.ObsSizeExplicit = true;
                        break;
                    case "--bench":
                        o.BenchSteps = ParseInt(Next(), 1000);
                        o.BenchExplicit = true;
                        break;
                    case "--bench-episodes": o.BenchEpisodes = ParseInt(Next(), 0); break;
                    case "--max-steps":
                        o.MaxSteps = Math.Clamp(ParseInt(Next(), TrainingEnv.Config.DefaultMaxSteps), 60, 20000);
                        o.MaxStepsExplicit = true;
                        break;
                    case "--stuck-report": o.StuckReport = true; break;
                    case "--no-course-filters": o.CourseFilters = false; break;
                    case "--strict-maps": o.StrictMaps = true; break;
                    case "--no-warps": NavDistanceField.WarpsEnabled = false; break;
                    case "--no-feet-resolution": NavDistanceField.FeetResolution = false; break;
                    case "--no-pocket-reach": NavDistanceField.PocketTolerantReach = false; break;
                    case "--verify-weights": o.VerifyWeights = Next(); break;
                    case "--export-contract-fixture": o.ExportContractFixtureDir = Next(); break;
                    case "--no-tracefan": o.NoTraceFan = true; break;
                    case "--scripted": o.Scripted = true; break;
                    case "--cvar":
                    case string cvarInline when cvarInline.StartsWith("--cvar=", StringComparison.Ordinal):
                    {
                        string kv = a.Length >= 7 ? a[7..] : (Next() ?? "");
                        int eq = kv.IndexOf('=');
                        if (eq <= 0 || eq >= kv.Length - 1)
                        {
                            o.MissingValueOption ??= "--cvar";
                            break;
                        }
                        string key = kv[..eq];
                        string val = kv[(eq + 1)..];
                        if (applyExtraCvars)
                            TrainingEnv.ExtraCvars[key] = val;
                        if (string.Equals(key, "bot_neural_failure_replay", StringComparison.OrdinalIgnoreCase)
                            && float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float fv)
                            && fv != 0f)
                        {
                            o.ReplayCvarRequested = true;
                        }
                        break;
                    }
                    case "--failure-replay-dir": o.FailureReplayDir = Next() ?? ""; break;
                    case "--failure-replay-host": o.FailureReplayHost = ParseInt(Next(), -1); break;
                    case "--failure-replay-run-id": o.FailureReplayRunId = Next() ?? ""; break;
                    case "--failure-replay-generation":
                        o.FailureReplayGeneration = Math.Max(1, ParseInt(Next(), 1));
                        o.FailureReplayGenerationExplicit = true;
                        break;
                    case "--debug": o.Debug = true; break;
                    case "--policy":
                    case "--eval-policy":
                    {
                        if (a == "--eval-policy")
                            o.EvalPolicyFlagged = true;
                        else
                            o.PolicyFlagged = true;

                        string? next = PeekNext();
                        if (string.IsNullOrWhiteSpace(next) || next.StartsWith("--", StringComparison.Ordinal) || next == "-h")
                        {
                            if (next is not null && string.IsNullOrWhiteSpace(next))
                                _ = Next();
                            o.MissingValueOption ??= a;
                        }
                        else
                        {
                            o.PolicyPath = Next();
                        }
                        break;
                    }
                    case "--policy-external": o.PolicyExternal = true; break;
                    case "--eval-held-out": o.EvalHeldOut = true; break;
                    case "--episode-json": o.EpisodeJsonPath = Next(); break;
                    case "--help" or "-h": o.ShowHelp = true; break;
                    default:
                        o.UnknownArgs.Add(a);
                        o.UnknownOption ??= a;
                        break;
                }
            }
            if (o.EvalPolicyFlagged && !o.BenchExplicit && o.BenchSteps <= 0)
                o.BenchSteps = 100000;
            return o;
        }

        private static int ParseInt(string? s, int fallback)
            => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
    }
}
