using System;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace VortexArena.Server.Bot.Neural;

/// <summary>
/// The learned locomotion policy: either a feed-forward MLP (<c>.vxpw</c> v1) or a recurrent
/// <c>MLP + GRU</c> network (<c>.vxpw</c> v2), its weights loaded from a file the Python trainer exports.
///
/// <para><b>Why a hand-written evaluator and not ONNX Runtime.</b> The network is tens to hundreds of thousands
/// of weights. ONNX Runtime would add a ~15 MB native dependency per platform to evaluate a handful of
/// matrix-vector products. The dedicated server has to build from a bare <c>git clone</c> (the same constraint
/// that drove the <c>Conductor.Protocol</c> vendoring decision in <c>VortexArena.Net.csproj</c>), so the
/// shipping game carries no ML runtime at all: a weight file and this class.</para>
///
/// <para><b>SIMD hot path (O8 / v2 GRU).</b> Each matrix's rows are zero-padded to an 8-float boundary at load
/// time (e.g. 322 -&gt; 328) so the inner GEMV loop has zero scalar tail, uses 8-row / 4-row unrolled
/// <see cref="Vector256{T}"/> + <see cref="Fma.MultiplyAdd"/> on x86-64 (with <see cref="AdvSimd.Arm64"/> and
/// portable <see cref="Vector{T}"/> fallbacks), vectorizes observation normalization, and evaluates
/// <c>tanh</c> and <c>sigmoid(u) = 0.5 + 0.5 * tanh(0.5 * u)</c> via a 13/12 rational minimax polynomial
/// (&lt;3e-7 max float32 error across the real line) with zero per-call heap allocations.</para>
///
/// <para><b>Shared weights, per-bot activations and hidden state.</b> One instance serves every bot on the
/// server; only the activation and GRU hidden-state buffers (<see cref="Scratch"/>) are per-caller, so the
/// evaluator is stateless and thread-safe for concurrent reads.</para>
/// </summary>
public sealed class PolicyNetwork
{
    /// <summary>File magic: "VXPW".</summary>
    private const uint Magic = 0x57505856;

    /// <summary>Feed-forward v1 on-disk layout version (preserved for backward compatibility).</summary>
    public const int Version = 1;

    /// <summary>Feed-forward v1 on-disk layout version.</summary>
    public const int Version1 = 1;

    /// <summary>Recurrent MLP+GRU v2 on-disk layout version.</summary>
    public const int Version2 = 2;

    /// <summary>v2 flags bit 0: concatenate <c>[trunk_out, h_next]</c> as input to the output head.</summary>
    public const uint FlagSkipConcat = 1u;

    private const uint KnownV2FlagsMask = FlagSkipConcat;
    private const int MaxLabelBytes = 4096;
    private const int MaxDim = 8192;
    private const int MaxLayers = 16;
    private const long MaxTensorFloats = 64L * 1024 * 1024; // 256 MB hard cap against malformed headers

    private const int SimdPad = 8;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Pad8(int n) => (n + (SimdPad - 1)) & ~(SimdPad - 1);

    /// <summary>Hidden-layer activation. Only the values the trainer can emit.</summary>
    public enum Activation : byte
    {
        /// <summary>Identity: the output layer.</summary>
        None = 0,
        Tanh = 1,
        Relu = 2,
    }

    private sealed class Layer
    {
        public int InSize, OutSize;
        public int PaddedInSize, PaddedOutSize;
        public float[] PaddedWeights = Array.Empty<float>(); // row-major [OutSize, PaddedInSize], zero-padded
        public float[] Biases = Array.Empty<float>();        // length PaddedOutSize, zero-padded
        public Activation Act;
    }

    // For v1: all layers (hidden + output). For v2: trunk layers only (0..trunk_layer_count-1).
    private readonly Layer[] _layers;
    private readonly Layer? _gruIh;       // [3*H, trunkOut] + bias_ih[3*H], Activation.None
    private readonly Layer? _gruHh;       // [3*H, H]        + bias_hh[3*H], Activation.None
    private readonly Layer? _headLayer;   // [outputSize, headIn] + biases,  Activation.None
    private readonly int _trunkOutSize;
    private readonly int _headInSize;
    private readonly int _paddedInputSize;

    /// <summary>Per-input mean (padded to <see cref="_paddedInputSize"/> with zeros), from the trainer's running normaliser.</summary>
    private readonly float[] _obsMean;

    /// <summary>Exact unpadded std stored for v2 round-trip fidelity (null on v1 to keep legacy write behavior).</summary>
    private readonly float[]? _obsStd;

    /// <summary>Per-input reciprocal standard deviation (padded to <see cref="_paddedInputSize"/> with zeros).</summary>
    private readonly float[] _obsInvStd;

    /// <summary>On-disk format version of this network (1 = feed-forward MLP, 2 = recurrent MLP+GRU).</summary>
    public int FileVersion => IsRecurrent ? Version2 : Version1;

    /// <summary>True when this policy carries a GRUCell recurrent core (<c>.vxpw</c> v2).</summary>
    public bool IsRecurrent { get; }

    /// <summary>GRU hidden state size <c>H</c> (0 for feed-forward v1 networks).</summary>
    public int GruHiddenSize { get; }

    /// <summary>True when v2 concatenates <c>[trunk_out, h_next]</c> into the output head (flags bit 0).</summary>
    public bool HasSkipConcat { get; }

    /// <summary>Raw v2 flags word (0 for v1).</summary>
    public uint Flags => HasSkipConcat ? FlagSkipConcat : 0u;

    /// <summary>Number of MLP trunk layers before the GRU (for v1, total layer count minus output head).</summary>
    public int TrunkLayerCount => IsRecurrent ? _layers.Length : Math.Max(0, _layers.Length - 1);

    /// <summary>Layout descriptor FNV-1a fingerprint verified on v2 load (0 for v1).</summary>
    public ulong LayoutFingerprint { get; }

    /// <summary>Expected observation length. A mismatch means the layout changed under the weights.</summary>
    public int InputSize { get; }

    /// <summary>Network output length; see <see cref="NeuralAction"/> for the head layout.</summary>
    public int OutputSize { get; }

    /// <summary>Free-form label the trainer stamps (run id, curriculum stage) for the console report.</summary>
    public string Label { get; }

    /// <summary>Total logical scalar parameters (excluding SIMD row padding), for the load log and perf bench.</summary>
    public long ParameterCount
    {
        get
        {
            long n = 0;
            foreach (Layer l in _layers) n += (long)l.InSize * l.OutSize + l.OutSize;
            if (IsRecurrent)
            {
                n += (long)_gruIh!.InSize * _gruIh.OutSize + _gruIh.OutSize;
                n += (long)_gruHh!.InSize * _gruHh.OutSize + _gruHh.OutSize;
                n += (long)_headLayer!.InSize * _headLayer.OutSize + _headLayer.OutSize;
            }
            return n;
        }
    }

    /// <summary>Widest logical layer, so callers can inspect the network width.</summary>
    public int MaxLayerWidth
    {
        get
        {
            int m = Math.Max(InputSize, OutputSize);
            foreach (Layer l in _layers) if (l.OutSize > m) m = l.OutSize;
            if (IsRecurrent)
            {
                if (GruHiddenSize > m) m = GruHiddenSize;
                if (_headInSize > m) m = _headInSize;
            }
            return m;
        }
    }

    private PolicyNetwork(Layer[] layers, float[] obsMean, float[] obsInvStd, string label)
    {
        _layers = layers;
        IsRecurrent = false;
        GruHiddenSize = 0;
        HasSkipConcat = false;
        LayoutFingerprint = 0;
        InputSize = layers[0].InSize;
        OutputSize = layers[^1].OutSize;
        _trunkOutSize = OutputSize;
        _headInSize = OutputSize;
        _paddedInputSize = Pad8(InputSize);
        _obsMean = new float[_paddedInputSize];
        _obsInvStd = new float[_paddedInputSize];
        obsMean.AsSpan(0, InputSize).CopyTo(_obsMean);
        obsInvStd.AsSpan(0, InputSize).CopyTo(_obsInvStd);
        Label = label;
    }

    private PolicyNetwork(int inputSize, int outputSize, ulong layoutFingerprint, Layer[] trunkLayers,
        int trunkOutSize, Layer gruIh, Layer gruHh, Layer headLayer, int gruHidden, bool skipConcat,
        float[] obsMean, float[] obsStd, float[] obsInvStd, string label)
    {
        if (!NeuralLayoutDescriptor.IsSupportedV2Contract(inputSize, layoutFingerprint))
            throw new ArgumentException(
                $"Unsupported v2 observation contract: input_size={inputSize}, layout_fingerprint=0x{layoutFingerprint:x16}. " +
                $"Expected {NeuralObservation.Size} (0x{NeuralLayoutDescriptor.CurrentFingerprint:x16}), " +
                $"{NeuralObservation.V2Size} (0x{NeuralLayoutDescriptor.V2Fingerprint:x16}), or " +
                $"{NeuralObservation.LegacySize} (0x{NeuralLayoutDescriptor.LegacyFingerprint:x16}).",
                nameof(inputSize));

        _layers = trunkLayers;
        _gruIh = gruIh;
        _gruHh = gruHh;
        _headLayer = headLayer;
        _trunkOutSize = trunkOutSize;
        _headInSize = headLayer.InSize;
        IsRecurrent = true;
        GruHiddenSize = gruHidden;
        HasSkipConcat = skipConcat;
        LayoutFingerprint = layoutFingerprint;
        InputSize = inputSize;
        OutputSize = outputSize;
        _paddedInputSize = Pad8(InputSize);
        _obsMean = new float[_paddedInputSize];
        _obsStd = new float[InputSize];
        _obsInvStd = new float[_paddedInputSize];
        obsMean.AsSpan(0, InputSize).CopyTo(_obsMean);
        obsStd.AsSpan(0, InputSize).CopyTo(_obsStd);
        obsInvStd.AsSpan(0, InputSize).CopyTo(_obsInvStd);
        Label = label;
    }

    /// <summary>
    /// Per-caller activation and GRU hidden-state buffers, padded to an 8-float boundary for branchless SIMD
    /// access with zero per-call heap allocations. One per bot (or one per thread in the trainer); never share
    /// across concurrent <see cref="Evaluate"/> calls or across distinct bots.
    /// </summary>
    public sealed class Scratch
    {
        internal readonly float[] A;
        internal readonly float[] B;
        internal readonly float[] H;
        internal readonly float[] GateI;
        internal readonly float[] GateG;
        internal readonly float[] Concat;

        /// <summary>Recurrent GRU hidden state width (0 for feed-forward v1 networks).</summary>
        public int HiddenSize { get; }

        /// <summary>
        /// Live GRU hidden state <c>h</c> (length <see cref="HiddenSize"/>; empty for v1 networks).
        /// Inspect or seed for tests and cross-language fixture verification.
        /// </summary>
        public Span<float> HiddenState => H.AsSpan(0, HiddenSize);

        public Scratch(PolicyNetwork net)
        {
            ArgumentNullException.ThrowIfNull(net);
            int w = Pad8(net.MaxLayerWidth);
            A = new float[w];
            B = new float[w];
            HiddenSize = net.GruHiddenSize;
            if (net.IsRecurrent)
            {
                H = new float[Pad8(net.GruHiddenSize)];
                int pad3H = Pad8(3 * net.GruHiddenSize);
                GateI = new float[pad3H];
                GateG = new float[pad3H];
                Concat = net.HasSkipConcat
                    ? new float[Pad8(net._trunkOutSize + net.GruHiddenSize)]
                    : Array.Empty<float>();
            }
            else
            {
                H = Array.Empty<float>();
                GateI = Array.Empty<float>();
                GateG = Array.Empty<float>();
                Concat = Array.Empty<float>();
            }
        }

        /// <summary>Zero the recurrent GRU hidden state (called on spawn, death, and episode reset).</summary>
        public void Reset()
        {
            if (H.Length > 0)
                Array.Clear(H);
        }
    }

    /// <summary>
    /// Run the forward pass. <paramref name="observation"/> is raw (un-normalised); normalisation happens
    /// here using the statistics baked into the weight file, so the caller never has to keep them in step.
    /// For v2 recurrent policies, updates <paramref name="scratch"/>'s GRU hidden state in place with zero
    /// heap allocations. Writes <see cref="OutputSize"/> values to <paramref name="output"/>.
    /// </summary>
    public void Evaluate(ReadOnlySpan<float> observation, Scratch scratch, Span<float> output)
    {
        if (observation.Length != InputSize)
            throw new ArgumentException($"observation is {observation.Length} floats, weights expect {InputSize}", nameof(observation));
        if (output.Length < OutputSize)
            throw new ArgumentException($"output needs {OutputSize} floats", nameof(output));
        ArgumentNullException.ThrowIfNull(scratch);

        float[] cur = scratch.A, next = scratch.B;
        if (cur.Length < Pad8(MaxLayerWidth) || next.Length < Pad8(MaxLayerWidth))
            throw new ArgumentException("scratch buffers are too small for this network", nameof(scratch));

        NormalizeObservation(observation, _obsMean, _obsInvStd, InputSize, _paddedInputSize, cur);

        for (int li = 0; li < _layers.Length; li++)
        {
            Layer l = _layers[li];
            Forward(l, cur, next);
            (cur, next) = (next, cur);
        }

        if (!IsRecurrent)
        {
            cur.AsSpan(0, OutputSize).CopyTo(output);
            return;
        }

        if (scratch.HiddenSize != GruHiddenSize
            || scratch.GateI.Length < 3 * GruHiddenSize
            || scratch.GateG.Length < 3 * GruHiddenSize
            || (HasSkipConcat && scratch.Concat.Length < Pad8(_headInSize)))
            throw new ArgumentException("scratch was constructed for a different recurrent architecture", nameof(scratch));

        // Exact PyTorch nn.GRUCell(trunk_out, H) equations:
        //   i = W_ih * x + b_ih,   g = W_hh * h + b_hh
        //   r = sigmoid(i_r + g_r), z = sigmoid(i_z + g_z)
        //   n = tanh(i_n + r * g_n)
        //   h_next = n + z * (h - n)
        Forward(_gruIh!, cur, scratch.GateI);
        Forward(_gruHh!, scratch.H, scratch.GateG);
        UpdateGruState(scratch.GateI, scratch.GateG, scratch.H, GruHiddenSize);

        float[] headIn;
        if (HasSkipConcat)
        {
            float[] concat = scratch.Concat;
            cur.AsSpan(0, _trunkOutSize).CopyTo(concat);
            scratch.H.AsSpan(0, GruHiddenSize).CopyTo(concat.AsSpan(_trunkOutSize));
            headIn = concat;
        }
        else
        {
            headIn = scratch.H;
        }

        Forward(_headLayer!, headIn, next);
        next.AsSpan(0, OutputSize).CopyTo(output);
    }

    /// <summary>
    /// Pure scalar reference forward pass using <see cref="MathF.Tanh"/> and <see cref="MathF.Exp"/> directly.
    /// Used by tests and diagnostics to verify the SIMD evaluator stays within &lt;1e-5 of scalar reference.
    /// For v2 recurrent networks, call an overload accepting <see cref="Scratch"/> or <see cref="Span{T}"/> hidden state.
    /// </summary>
    public void EvaluateScalarReference(ReadOnlySpan<float> observation, Span<float> output)
    {
        if (IsRecurrent)
            throw new InvalidOperationException(
                "Recurrent policy requires hidden state; call EvaluateScalarReference(obs, scratch, output) or EvaluateScalarReference(obs, hidden, output).");
        EvaluateScalarReferenceCore(observation, Span<float>.Empty, output);
    }

    /// <summary>
    /// Pure scalar reference forward pass supporting both v1 feed-forward and v2 recurrent networks (updating
    /// <paramref name="scratch"/>'s hidden state in place using exact <see cref="MathF.Exp"/> and <see cref="MathF.Tanh"/>).
    /// </summary>
    public void EvaluateScalarReference(ReadOnlySpan<float> observation, Scratch scratch, Span<float> output)
    {
        ArgumentNullException.ThrowIfNull(scratch);
        if (IsRecurrent && scratch.HiddenSize != GruHiddenSize)
            throw new ArgumentException($"scratch hidden size {scratch.HiddenSize} != {GruHiddenSize}", nameof(scratch));
        EvaluateScalarReferenceCore(observation, IsRecurrent ? scratch.HiddenState : Span<float>.Empty, output);
    }

    /// <summary>
    /// Pure scalar reference forward pass supporting both v1 feed-forward and v2 recurrent networks (updating
    /// <paramref name="hidden"/> in place for v2 using exact <see cref="MathF.Exp"/> and <see cref="MathF.Tanh"/>).
    /// </summary>
    public void EvaluateScalarReference(ReadOnlySpan<float> observation, Span<float> hidden, Span<float> output)
    {
        if (IsRecurrent && hidden.Length != GruHiddenSize)
            throw new ArgumentException($"hidden state length {hidden.Length} != {GruHiddenSize}", nameof(hidden));
        EvaluateScalarReferenceCore(observation, hidden, output);
    }

    private void EvaluateScalarReferenceCore(ReadOnlySpan<float> observation, Span<float> hidden, Span<float> output)
    {
        if (observation.Length != InputSize)
            throw new ArgumentException($"observation is {observation.Length} floats, weights expect {InputSize}", nameof(observation));
        if (output.Length < OutputSize)
            throw new ArgumentException($"output needs {OutputSize} floats", nameof(output));

        int width = MaxLayerWidth;
        var cur = new float[width];
        var next = new float[width];

        for (int i = 0; i < InputSize; i++)
        {
            float v = (observation[i] - _obsMean[i]) * _obsInvStd[i];
            cur[i] = v < -10f ? -10f : v > 10f ? 10f : v;
        }

        for (int li = 0; li < _layers.Length; li++)
        {
            ForwardScalar(_layers[li], cur, next);
            (cur, next) = (next, cur);
        }

        if (!IsRecurrent)
        {
            cur.AsSpan(0, OutputSize).CopyTo(output);
            return;
        }

        int hSize = GruHiddenSize;
        var gateI = new float[3 * hSize];
        var gateG = new float[3 * hSize];
        var hArr = new float[hSize];
        hidden.CopyTo(hArr);

        ForwardScalar(_gruIh!, cur, gateI);
        ForwardScalar(_gruHh!, hArr, gateG);

        for (int k = 0; k < hSize; k++)
        {
            float r = SigmoidScalar(gateI[k] + gateG[k]);
            float z = SigmoidScalar(gateI[hSize + k] + gateG[hSize + k]);
            float n = MathF.Tanh(gateI[2 * hSize + k] + r * gateG[2 * hSize + k]);
            float hp = hArr[k];
            hArr[k] = n + z * (hp - n);
        }
        hArr.CopyTo(hidden);

        float[] headIn;
        if (HasSkipConcat)
        {
            headIn = new float[_headInSize];
            cur.AsSpan(0, _trunkOutSize).CopyTo(headIn);
            hArr.AsSpan(0, hSize).CopyTo(headIn.AsSpan(_trunkOutSize));
        }
        else
        {
            headIn = hArr;
        }

        ForwardScalar(_headLayer!, headIn, next);
        next.AsSpan(0, OutputSize).CopyTo(output);
    }

    private static void ForwardScalar(Layer l, float[] input, float[] output)
    {
        int inSize = l.InSize, outSize = l.OutSize, stride = l.PaddedInSize;
        float[] w = l.PaddedWeights;
        float[] b = l.Biases;
        for (int o = 0; o < outSize; o++)
        {
            int row = o * stride;
            float sum = b[o];
            for (int i = 0; i < inSize; i++)
                sum += w[row + i] * input[i];
            output[o] = l.Act switch
            {
                Activation.Tanh => MathF.Tanh(sum),
                Activation.Relu => sum > 0f ? sum : 0f,
                _ => sum,
            };
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float SigmoidScalar(float u)
    {
        if (u >= 0f)
            return 1f / (1f + MathF.Exp(-u));
        float e = MathF.Exp(u);
        return e / (1f + e);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateGruState(float[] gateI, float[] gateG, float[] hidden, int hSize)
    {
        if (Fma.IsSupported && Avx.IsSupported)
            UpdateGruStateAvxFma(gateI, gateG, hidden, hSize);
        else if (AdvSimd.Arm64.IsSupported)
            UpdateGruStateArm64(gateI, gateG, hidden, hSize);
        else
            UpdateGruStateScalar(gateI, gateG, hidden, hSize);
    }

    private static void UpdateGruStateAvxFma(float[] gateI, float[] gateG, float[] hidden, int hSize)
    {
        ref float iRef = ref MemoryMarshal.GetArrayDataReference(gateI);
        ref float gRef = ref MemoryMarshal.GetArrayDataReference(gateG);
        ref float hRef = ref MemoryMarshal.GetArrayDataReference(hidden);
        nuint h = (nuint)hSize;
        nuint h2 = h + h;

        int k = 0;
        for (; k <= hSize - 8; k += 8)
        {
            nuint uk = (nuint)k;
            Vector256<float> rIn = Avx.Add(Vector256.LoadUnsafe(ref iRef, uk), Vector256.LoadUnsafe(ref gRef, uk));
            Vector256<float> r = SigmoidVec256(rIn);

            Vector256<float> zIn = Avx.Add(Vector256.LoadUnsafe(ref iRef, h + uk), Vector256.LoadUnsafe(ref gRef, h + uk));
            Vector256<float> z = SigmoidVec256(zIn);

            Vector256<float> nIn = Fma.MultiplyAdd(r, Vector256.LoadUnsafe(ref gRef, h2 + uk), Vector256.LoadUnsafe(ref iRef, h2 + uk));
            Vector256<float> n = TanhVec256(nIn);

            Vector256<float> hp = Vector256.LoadUnsafe(ref hRef, uk);
            Vector256<float> hNext = Fma.MultiplyAdd(z, Avx.Subtract(hp, n), n);
            hNext.StoreUnsafe(ref hRef, uk);
        }

        for (; k < hSize; k++)
        {
            float r = SigmoidScalar(gateI[k] + gateG[k]);
            float z = SigmoidScalar(gateI[hSize + k] + gateG[hSize + k]);
            float n = MathF.Tanh(gateI[2 * hSize + k] + r * gateG[2 * hSize + k]);
            float hp = hidden[k];
            hidden[k] = n + z * (hp - n);
        }
    }

    private static void UpdateGruStateArm64(float[] gateI, float[] gateG, float[] hidden, int hSize)
    {
        ref float iRef = ref MemoryMarshal.GetArrayDataReference(gateI);
        ref float gRef = ref MemoryMarshal.GetArrayDataReference(gateG);
        ref float hRef = ref MemoryMarshal.GetArrayDataReference(hidden);
        nuint h = (nuint)hSize;
        nuint h2 = h + h;

        int k = 0;
        for (; k <= hSize - 4; k += 4)
        {
            nuint uk = (nuint)k;
            Vector128<float> rIn = AdvSimd.Add(Vector128.LoadUnsafe(ref iRef, uk), Vector128.LoadUnsafe(ref gRef, uk));
            Vector128<float> r = SigmoidVec128(rIn);

            Vector128<float> zIn = AdvSimd.Add(Vector128.LoadUnsafe(ref iRef, h + uk), Vector128.LoadUnsafe(ref gRef, h + uk));
            Vector128<float> z = SigmoidVec128(zIn);

            Vector128<float> nIn = AdvSimd.FusedMultiplyAdd(Vector128.LoadUnsafe(ref iRef, h2 + uk), r, Vector128.LoadUnsafe(ref gRef, h2 + uk));
            Vector128<float> n = TanhVec128(nIn);

            Vector128<float> hp = Vector128.LoadUnsafe(ref hRef, uk);
            Vector128<float> hNext = AdvSimd.FusedMultiplyAdd(n, z, AdvSimd.Subtract(hp, n));
            hNext.StoreUnsafe(ref hRef, uk);
        }

        for (; k < hSize; k++)
        {
            float r = SigmoidScalar(gateI[k] + gateG[k]);
            float z = SigmoidScalar(gateI[hSize + k] + gateG[hSize + k]);
            float n = MathF.Tanh(gateI[2 * hSize + k] + r * gateG[2 * hSize + k]);
            float hp = hidden[k];
            hidden[k] = n + z * (hp - n);
        }
    }

    private static void UpdateGruStateScalar(float[] gateI, float[] gateG, float[] hidden, int hSize)
    {
        for (int k = 0; k < hSize; k++)
        {
            float r = SigmoidScalar(gateI[k] + gateG[k]);
            float z = SigmoidScalar(gateI[hSize + k] + gateG[hSize + k]);
            float n = MathF.Tanh(gateI[2 * hSize + k] + r * gateG[2 * hSize + k]);
            float hp = hidden[k];
            hidden[k] = n + z * (hp - n);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void NormalizeObservation(ReadOnlySpan<float> observation, float[] mean, float[] invStd,
        int inputSize, int paddedInputSize, float[] dest)
    {
        ref float obsRef = ref MemoryMarshal.GetReference(observation);
        ref float meanRef = ref MemoryMarshal.GetArrayDataReference(mean);
        ref float invRef = ref MemoryMarshal.GetArrayDataReference(invStd);
        ref float dstRef = ref MemoryMarshal.GetArrayDataReference(dest);

        int i = 0;
        if (Avx.IsSupported)
        {
            Vector256<float> lo = Vector256.Create(-10f);
            Vector256<float> hi = Vector256.Create(10f);
            for (; i <= inputSize - 8; i += 8)
            {
                Vector256<float> x = Vector256.LoadUnsafe(ref obsRef, (nuint)i);
                Vector256<float> m = Vector256.LoadUnsafe(ref meanRef, (nuint)i);
                Vector256<float> s = Vector256.LoadUnsafe(ref invRef, (nuint)i);
                Vector256<float> v = Avx.Multiply(Avx.Subtract(x, m), s);
                v = Avx.Min(Avx.Max(v, lo), hi);
                v.StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
        else if (AdvSimd.IsSupported)
        {
            Vector128<float> lo = Vector128.Create(-10f);
            Vector128<float> hi = Vector128.Create(10f);
            for (; i <= inputSize - 4; i += 4)
            {
                Vector128<float> x = Vector128.LoadUnsafe(ref obsRef, (nuint)i);
                Vector128<float> m = Vector128.LoadUnsafe(ref meanRef, (nuint)i);
                Vector128<float> s = Vector128.LoadUnsafe(ref invRef, (nuint)i);
                Vector128<float> v = AdvSimd.Multiply(AdvSimd.Subtract(x, m), s);
                v = AdvSimd.Min(AdvSimd.Max(v, lo), hi);
                v.StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
        else if (Vector.IsHardwareAccelerated)
        {
            int lanes = Vector<float>.Count;
            var lo = new Vector<float>(-10f);
            var hi = new Vector<float>(10f);
            for (; i <= inputSize - lanes; i += lanes)
            {
                var x = new Vector<float>(observation.Slice(i, lanes));
                var m = new Vector<float>(mean, i);
                var s = new Vector<float>(invStd, i);
                Vector<float> v = Vector.Min(Vector.Max((x - m) * s, lo), hi);
                v.CopyTo(dest, i);
            }
        }

        for (; i < inputSize; i++)
        {
            float v = (observation[i] - mean[i]) * invStd[i];
            dest[i] = v < -10f ? -10f : v > 10f ? 10f : v;
        }
        for (int p = inputSize; p < paddedInputSize; p++)
            dest[p] = 0f;
    }

    private static void Forward(Layer l, float[] input, float[] output)
    {
        if (Fma.IsSupported && Avx.IsSupported)
            ForwardAvxFma(l, input, output);
        else if (AdvSimd.Arm64.IsSupported)
            ForwardArm64(l, input, output);
        else
            ForwardPortable(l, input, output);

        for (int p = l.OutSize; p < l.PaddedOutSize; p++)
            output[p] = 0f;
    }

    private static void ForwardAvxFma(Layer l, float[] input, float[] output)
    {
        int paddedIn = l.PaddedInSize;
        int outSize = l.OutSize;
        ref float wRef = ref MemoryMarshal.GetArrayDataReference(l.PaddedWeights);
        ref float inRef = ref MemoryMarshal.GetArrayDataReference(input);
        ref float bRef = ref MemoryMarshal.GetArrayDataReference(l.Biases);
        ref float outRef = ref MemoryMarshal.GetArrayDataReference(output);

        int o = 0;
        Activation act = l.Act;
        nuint stride = (nuint)paddedIn;
        for (; o <= outSize - 8; o += 8)
        {
            Vector256<float> dot8 = Dot8AvxFma(ref wRef, ref inRef, (nuint)o * stride, stride);
            Vector256<float> sum8 = Avx.Add(dot8, Vector256.LoadUnsafe(ref bRef, (nuint)o));
            if (act == Activation.Tanh)
                sum8 = TanhVec256(sum8);
            else if (act == Activation.Relu)
                sum8 = Avx.Max(sum8, Vector256<float>.Zero);
            sum8.StoreUnsafe(ref outRef, (nuint)o);
        }

        int tailStart = o;
        for (; o <= outSize - 4; o += 4)
        {
            Vector128<float> sum4 = Sse.Add(
                Dot4AvxFma(ref wRef, ref inRef, (nuint)o * stride, stride),
                Vector128.LoadUnsafe(ref bRef, (nuint)o));
            sum4.StoreUnsafe(ref outRef, (nuint)o);
        }

        for (; o < outSize; o++)
        {
            nuint row = (nuint)o * stride;
            Vector256<float> acc = Vector256<float>.Zero;
            for (nuint i = 0; i < stride; i += 8)
                acc = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, row + i), Vector256.LoadUnsafe(ref inRef, i), acc);
            output[o] = Vector256.Sum(acc) + l.Biases[o];
        }

        if (tailStart < outSize)
        {
            if (act == Activation.Tanh)
                ApplyTanhAvxFma(ref Unsafe.Add(ref outRef, tailStart), outSize - tailStart);
            else if (act == Activation.Relu)
                ApplyReluAvx(ref Unsafe.Add(ref outRef, tailStart), outSize - tailStart);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Dot8AvxFma(ref float wRef, ref float inRef, nuint r0, nuint stride)
    {
        nuint r1 = r0 + stride;
        nuint r2 = r1 + stride;
        nuint r3 = r2 + stride;
        nuint r4 = r3 + stride;
        nuint r5 = r4 + stride;
        nuint r6 = r5 + stride;
        nuint r7 = r6 + stride;

        Vector256<float> acc0 = Vector256<float>.Zero;
        Vector256<float> acc1 = Vector256<float>.Zero;
        Vector256<float> acc2 = Vector256<float>.Zero;
        Vector256<float> acc3 = Vector256<float>.Zero;
        Vector256<float> acc4 = Vector256<float>.Zero;
        Vector256<float> acc5 = Vector256<float>.Zero;
        Vector256<float> acc6 = Vector256<float>.Zero;
        Vector256<float> acc7 = Vector256<float>.Zero;

        for (nuint i = 0; i < stride; i += 8)
        {
            Vector256<float> vi = Vector256.LoadUnsafe(ref inRef, i);
            acc0 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r0 + i), vi, acc0);
            acc1 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r1 + i), vi, acc1);
            acc2 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r2 + i), vi, acc2);
            acc3 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r3 + i), vi, acc3);
            acc4 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r4 + i), vi, acc4);
            acc5 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r5 + i), vi, acc5);
            acc6 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r6 + i), vi, acc6);
            acc7 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r7 + i), vi, acc7);
        }

        Vector256<float> h01 = Avx.HorizontalAdd(acc0, acc1);
        Vector256<float> h23 = Avx.HorizontalAdd(acc2, acc3);
        Vector256<float> sumLo = Avx.HorizontalAdd(h01, h23);
        Vector128<float> lo4 = Sse.Add(sumLo.GetLower(), sumLo.GetUpper());

        Vector256<float> h45 = Avx.HorizontalAdd(acc4, acc5);
        Vector256<float> h67 = Avx.HorizontalAdd(acc6, acc7);
        Vector256<float> sumHi = Avx.HorizontalAdd(h45, h67);
        Vector128<float> hi4 = Sse.Add(sumHi.GetLower(), sumHi.GetUpper());

        return Vector256.Create(lo4, hi4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> Dot4AvxFma(ref float wRef, ref float inRef, nuint r0, nuint stride)
    {
        nuint r1 = r0 + stride;
        nuint r2 = r1 + stride;
        nuint r3 = r2 + stride;

        Vector256<float> acc0 = Vector256<float>.Zero;
        Vector256<float> acc1 = Vector256<float>.Zero;
        Vector256<float> acc2 = Vector256<float>.Zero;
        Vector256<float> acc3 = Vector256<float>.Zero;

        for (nuint i = 0; i < stride; i += 8)
        {
            Vector256<float> vi = Vector256.LoadUnsafe(ref inRef, i);
            acc0 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r0 + i), vi, acc0);
            acc1 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r1 + i), vi, acc1);
            acc2 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r2 + i), vi, acc2);
            acc3 = Fma.MultiplyAdd(Vector256.LoadUnsafe(ref wRef, r3 + i), vi, acc3);
        }

        Vector256<float> h01 = Avx.HorizontalAdd(acc0, acc1);
        Vector256<float> h23 = Avx.HorizontalAdd(acc2, acc3);
        Vector256<float> sum256 = Avx.HorizontalAdd(h01, h23);
        return Sse.Add(sum256.GetLower(), sum256.GetUpper());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> SigmoidVec256(Vector256<float> u)
        => Fma.MultiplyAdd(Half256, TanhVec256(Avx.Multiply(Half256, u)), Half256);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> TanhVec256(Vector256<float> x)
    {
        x = Avx.Min(Avx.Max(x, TanhClampNeg256), TanhClampPos256);
        Vector256<float> x2 = Avx.Multiply(x, x);

        Vector256<float> p = Fma.MultiplyAdd(TanhA13_256, x2, TanhA11_256);
        p = Fma.MultiplyAdd(p, x2, TanhA9_256);
        p = Fma.MultiplyAdd(p, x2, TanhA7_256);
        p = Fma.MultiplyAdd(p, x2, TanhA5_256);
        p = Fma.MultiplyAdd(p, x2, TanhA3_256);
        p = Fma.MultiplyAdd(p, x2, TanhA1_256);
        p = Avx.Multiply(x, p);

        Vector256<float> q = Fma.MultiplyAdd(TanhB6_256, x2, TanhB4_256);
        q = Fma.MultiplyAdd(q, x2, TanhB2_256);
        q = Fma.MultiplyAdd(q, x2, TanhB0_256);

        Vector256<float> y = Avx.Divide(p, q);
        return Avx.Min(Avx.Max(y, TanhOneNeg256), TanhOnePos256);
    }

    // Eigen 13/12 rational minimax tanh on [-9, 9]: max float32 error < 2.4e-7 across (-inf, +inf).
    private static readonly Vector256<float> Half256 = Vector256.Create(0.5f);
    private static readonly Vector256<float> TanhClampNeg256 = Vector256.Create(-9f);
    private static readonly Vector256<float> TanhClampPos256 = Vector256.Create(9f);
    private static readonly Vector256<float> TanhOneNeg256 = Vector256.Create(-1f);
    private static readonly Vector256<float> TanhOnePos256 = Vector256.Create(1f);
    private static readonly Vector256<float> TanhA13_256 = Vector256.Create(-2.76076847742355e-16f);
    private static readonly Vector256<float> TanhA11_256 = Vector256.Create(2.00018790482477e-13f);
    private static readonly Vector256<float> TanhA9_256 = Vector256.Create(-8.60467152213735e-11f);
    private static readonly Vector256<float> TanhA7_256 = Vector256.Create(5.12229709037114e-08f);
    private static readonly Vector256<float> TanhA5_256 = Vector256.Create(1.48572235717979e-05f);
    private static readonly Vector256<float> TanhA3_256 = Vector256.Create(6.37261928875436e-04f);
    private static readonly Vector256<float> TanhA1_256 = Vector256.Create(4.89352455891786e-03f);
    private static readonly Vector256<float> TanhB6_256 = Vector256.Create(1.19825839466702e-06f);
    private static readonly Vector256<float> TanhB4_256 = Vector256.Create(1.18534705686654e-04f);
    private static readonly Vector256<float> TanhB2_256 = Vector256.Create(2.26843463243900e-03f);
    private static readonly Vector256<float> TanhB0_256 = Vector256.Create(4.89352518554385e-03f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyTanhAvxFma(ref float outRef, int outSize)
    {
        int i = 0;
        for (; i <= outSize - 8; i += 8)
            TanhVec256(Vector256.LoadUnsafe(ref outRef, (nuint)i)).StoreUnsafe(ref outRef, (nuint)i);
        for (; i < outSize; i++)
        {
            ref float v = ref Unsafe.Add(ref outRef, i);
            v = MathF.Tanh(v);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyReluAvx(ref float outRef, int outSize)
    {
        Vector256<float> zero = Vector256<float>.Zero;
        int i = 0;
        for (; i <= outSize - 8; i += 8)
            Avx.Max(Vector256.LoadUnsafe(ref outRef, (nuint)i), zero).StoreUnsafe(ref outRef, (nuint)i);
        for (; i < outSize; i++)
        {
            ref float v = ref Unsafe.Add(ref outRef, i);
            if (v < 0f) v = 0f;
        }
    }

    private static void ForwardArm64(Layer l, float[] input, float[] output)
    {
        int paddedIn = l.PaddedInSize;
        int outSize = l.OutSize;
        ref float wRef = ref MemoryMarshal.GetArrayDataReference(l.PaddedWeights);
        ref float inRef = ref MemoryMarshal.GetArrayDataReference(input);
        ref float outRef = ref MemoryMarshal.GetArrayDataReference(output);

        int o = 0;
        for (; o <= outSize - 4; o += 4)
        {
            nuint r0 = (nuint)(o * paddedIn);
            nuint r1 = r0 + (nuint)paddedIn;
            nuint r2 = r1 + (nuint)paddedIn;
            nuint r3 = r2 + (nuint)paddedIn;

            Vector128<float> acc0 = Vector128<float>.Zero;
            Vector128<float> acc1 = Vector128<float>.Zero;
            Vector128<float> acc2 = Vector128<float>.Zero;
            Vector128<float> acc3 = Vector128<float>.Zero;

            for (nuint i = 0; i < (nuint)paddedIn; i += 4)
            {
                Vector128<float> vi = Vector128.LoadUnsafe(ref inRef, i);
                acc0 = AdvSimd.FusedMultiplyAdd(acc0, Vector128.LoadUnsafe(ref wRef, r0 + i), vi);
                acc1 = AdvSimd.FusedMultiplyAdd(acc1, Vector128.LoadUnsafe(ref wRef, r1 + i), vi);
                acc2 = AdvSimd.FusedMultiplyAdd(acc2, Vector128.LoadUnsafe(ref wRef, r2 + i), vi);
                acc3 = AdvSimd.FusedMultiplyAdd(acc3, Vector128.LoadUnsafe(ref wRef, r3 + i), vi);
            }

            output[o + 0] = Vector128.Sum(acc0) + l.Biases[o + 0];
            output[o + 1] = Vector128.Sum(acc1) + l.Biases[o + 1];
            output[o + 2] = Vector128.Sum(acc2) + l.Biases[o + 2];
            output[o + 3] = Vector128.Sum(acc3) + l.Biases[o + 3];
        }

        for (; o < outSize; o++)
        {
            nuint row = (nuint)(o * paddedIn);
            Vector128<float> acc = Vector128<float>.Zero;
            for (nuint i = 0; i < (nuint)paddedIn; i += 4)
                acc = AdvSimd.FusedMultiplyAdd(acc, Vector128.LoadUnsafe(ref wRef, row + i), Vector128.LoadUnsafe(ref inRef, i));
            output[o] = Vector128.Sum(acc) + l.Biases[o];
        }

        if (l.Act == Activation.Tanh)
            ApplyTanhArm64(ref outRef, outSize);
        else if (l.Act == Activation.Relu)
        {
            Vector128<float> zero = Vector128<float>.Zero;
            int i = 0;
            for (; i <= outSize - 4; i += 4)
                AdvSimd.Max(Vector128.LoadUnsafe(ref outRef, (nuint)i), zero).StoreUnsafe(ref outRef, (nuint)i);
            for (; i < outSize; i++) if (output[i] < 0f) output[i] = 0f;
        }
    }

    private static readonly Vector128<float> Half128 = Vector128.Create(0.5f);
    private static readonly Vector128<float> TanhClampNeg128 = Vector128.Create(-9f);
    private static readonly Vector128<float> TanhClampPos128 = Vector128.Create(9f);
    private static readonly Vector128<float> TanhOneNeg128 = Vector128.Create(-1f);
    private static readonly Vector128<float> TanhOnePos128 = Vector128.Create(1f);
    private static readonly Vector128<float> TanhA13_128 = Vector128.Create(-2.76076847742355e-16f);
    private static readonly Vector128<float> TanhA11_128 = Vector128.Create(2.00018790482477e-13f);
    private static readonly Vector128<float> TanhA9_128 = Vector128.Create(-8.60467152213735e-11f);
    private static readonly Vector128<float> TanhA7_128 = Vector128.Create(5.12229709037114e-08f);
    private static readonly Vector128<float> TanhA5_128 = Vector128.Create(1.48572235717979e-05f);
    private static readonly Vector128<float> TanhA3_128 = Vector128.Create(6.37261928875436e-04f);
    private static readonly Vector128<float> TanhA1_128 = Vector128.Create(4.89352455891786e-03f);
    private static readonly Vector128<float> TanhB6_128 = Vector128.Create(1.19825839466702e-06f);
    private static readonly Vector128<float> TanhB4_128 = Vector128.Create(1.18534705686654e-04f);
    private static readonly Vector128<float> TanhB2_128 = Vector128.Create(2.26843463243900e-03f);
    private static readonly Vector128<float> TanhB0_128 = Vector128.Create(4.89352518554385e-03f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> SigmoidVec128(Vector128<float> u)
        => AdvSimd.FusedMultiplyAdd(Half128, Half128, TanhVec128(AdvSimd.Multiply(Half128, u)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<float> TanhVec128(Vector128<float> x)
    {
        x = AdvSimd.Min(AdvSimd.Max(x, TanhClampNeg128), TanhClampPos128);
        Vector128<float> x2 = AdvSimd.Multiply(x, x);

        Vector128<float> p = AdvSimd.FusedMultiplyAdd(TanhA11_128, TanhA13_128, x2);
        p = AdvSimd.FusedMultiplyAdd(TanhA9_128, p, x2);
        p = AdvSimd.FusedMultiplyAdd(TanhA7_128, p, x2);
        p = AdvSimd.FusedMultiplyAdd(TanhA5_128, p, x2);
        p = AdvSimd.FusedMultiplyAdd(TanhA3_128, p, x2);
        p = AdvSimd.FusedMultiplyAdd(TanhA1_128, p, x2);
        p = AdvSimd.Multiply(x, p);

        Vector128<float> q = AdvSimd.FusedMultiplyAdd(TanhB4_128, TanhB6_128, x2);
        q = AdvSimd.FusedMultiplyAdd(TanhB2_128, q, x2);
        q = AdvSimd.FusedMultiplyAdd(TanhB0_128, q, x2);

        return AdvSimd.Min(AdvSimd.Max(AdvSimd.Arm64.Divide(p, q), TanhOneNeg128), TanhOnePos128);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyTanhArm64(ref float outRef, int outSize)
    {
        int i = 0;
        for (; i <= outSize - 4; i += 4)
            TanhVec128(Vector128.LoadUnsafe(ref outRef, (nuint)i)).StoreUnsafe(ref outRef, (nuint)i);
        for (; i < outSize; i++)
        {
            ref float v = ref Unsafe.Add(ref outRef, i);
            v = MathF.Tanh(v);
        }
    }

    private static void ForwardPortable(Layer l, float[] input, float[] output)
    {
        int paddedIn = l.PaddedInSize, outSize = l.OutSize;
        float[] w = l.PaddedWeights;
        int lanes = Vector<float>.Count;

        int o = 0;
        if (paddedIn >= lanes)
        {
            for (; o <= outSize - 4; o += 4)
            {
                int r0 = o * paddedIn, r1 = r0 + paddedIn, r2 = r1 + paddedIn, r3 = r2 + paddedIn;
                var acc0 = Vector<float>.Zero;
                var acc1 = Vector<float>.Zero;
                var acc2 = Vector<float>.Zero;
                var acc3 = Vector<float>.Zero;
                int i = 0;
                for (; i <= paddedIn - lanes; i += lanes)
                {
                    var vi = new Vector<float>(input, i);
                    acc0 += new Vector<float>(w, r0 + i) * vi;
                    acc1 += new Vector<float>(w, r1 + i) * vi;
                    acc2 += new Vector<float>(w, r2 + i) * vi;
                    acc3 += new Vector<float>(w, r3 + i) * vi;
                }
                float s0 = l.Biases[o + 0] + Vector.Sum(acc0);
                float s1 = l.Biases[o + 1] + Vector.Sum(acc1);
                float s2 = l.Biases[o + 2] + Vector.Sum(acc2);
                float s3 = l.Biases[o + 3] + Vector.Sum(acc3);
                for (; i < paddedIn; i++)
                {
                    float vi = input[i];
                    s0 += w[r0 + i] * vi;
                    s1 += w[r1 + i] * vi;
                    s2 += w[r2 + i] * vi;
                    s3 += w[r3 + i] * vi;
                }
                output[o + 0] = s0;
                output[o + 1] = s1;
                output[o + 2] = s2;
                output[o + 3] = s3;
            }
        }

        for (; o < outSize; o++)
        {
            int row = o * paddedIn;
            float sum = l.Biases[o];
            int i = 0;
            if (paddedIn >= lanes)
            {
                var acc = Vector<float>.Zero;
                for (; i <= paddedIn - lanes; i += lanes)
                    acc += new Vector<float>(w, row + i) * new Vector<float>(input, i);
                sum += Vector.Sum(acc);
            }
            for (; i < paddedIn; i++) sum += w[row + i] * input[i];
            output[o] = sum;
        }

        if (l.Act == Activation.Tanh)
            for (int i = 0; i < outSize; i++) output[i] = MathF.Tanh(output[i]);
        else if (l.Act == Activation.Relu)
            for (int i = 0; i < outSize; i++) if (output[i] < 0f) output[i] = 0f;
    }

    // =============================================================================================
    // load / save
    // =============================================================================================

    /// <summary>
    /// Read a weight file (v1 feed-forward or v2 recurrent MLP+GRU). Returns null for anything malformed.
    /// Null means "fall back to the classic steer and log once", never an exception into the server tick:
    /// a bad weight file must not stop a match.
    /// </summary>
    public static PolicyNetwork? Read(Stream stream, out string? error)
    {
        error = null;
        try
        {
            using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (r.ReadUInt32() != Magic) { error = "not a policy weight file"; return null; }
            int version = r.ReadInt32();
            return version switch
            {
                Version1 => ReadV1(r, out error),
                Version2 => ReadV2(r, stream, out error),
                _ => Fail($"weight file version {version}, this build reads {Version1} or {Version2}", out error),
            };
        }
        catch (EndOfStreamException) { error = "weight file is truncated"; return null; }
        catch (FormatException e) { error = $"corrupt weight file: {e.Message}"; return null; }
        catch (InvalidDataException e) { error = $"corrupt weight file: {e.Message}"; return null; }
        catch (OverflowException) { error = "weight file dimensions overflow"; return null; }
        catch (IOException e) { error = e.Message; return null; }
    }

    private static PolicyNetwork? Fail(string message, out string? error)
    {
        error = message;
        return null;
    }

    private static PolicyNetwork? ReadV1(BinaryReader r, out string? error)
    {
        error = null;
        string label = r.ReadString();
        int inputSize = r.ReadInt32();
        int layerCount = r.ReadInt32();
        if (inputSize <= 0 || inputSize > MaxDim || layerCount <= 0 || layerCount > MaxLayers)
            return Fail($"implausible architecture: {inputSize} inputs, {layerCount} layers", out error);

        var mean = new float[inputSize];
        var invStd = new float[inputSize];
        for (int i = 0; i < inputSize; i++) mean[i] = r.ReadSingle();
        for (int i = 0; i < inputSize; i++)
        {
            float sd = r.ReadSingle();
            invStd[i] = MathF.Abs(sd) < 1e-6f ? 1f : 1f / sd;
        }

        var layers = new Layer[layerCount];
        int prev = inputSize;
        for (int li = 0; li < layerCount; li++)
        {
            int outSize = r.ReadInt32();
            var act = (Activation)r.ReadByte();
            if (outSize <= 0 || outSize > MaxDim)
                return Fail($"layer {li} has {outSize} outputs", out error);

            int paddedIn = Pad8(prev);
            int paddedOut = Pad8(outSize);
            long paddedCount = (long)paddedIn * outSize;
            if (paddedCount <= 0 || paddedCount > int.MaxValue)
                return Fail($"layer {li} is too large", out error);

            var layer = new Layer
            {
                InSize = prev,
                OutSize = outSize,
                PaddedInSize = paddedIn,
                PaddedOutSize = paddedOut,
                Act = act,
                PaddedWeights = new float[paddedCount],
                Biases = new float[paddedOut],
            };

            for (int o = 0; o < outSize; o++)
            {
                int row = o * paddedIn;
                for (int i = 0; i < prev; i++)
                    layer.PaddedWeights[row + i] = r.ReadSingle();
            }
            for (int o = 0; o < outSize; o++)
                layer.Biases[o] = r.ReadSingle();

            layers[li] = layer;
            prev = outSize;
        }

        return new PolicyNetwork(layers, mean, invStd, label);
    }

    private static PolicyNetwork? ReadV2(BinaryReader r, Stream stream, out string? error)
    {
        error = null;

        // 3. Label (bounded 7-bit length-prefixed UTF-8, byte-identical to BinaryReader.ReadString).
        int labelLen = r.Read7BitEncodedInt();
        if (labelLen < 0 || labelLen > MaxLabelBytes)
            return Fail($"implausible v2 label length: {labelLen}", out error);
        byte[] labelBytes = labelLen == 0 ? Array.Empty<byte>() : r.ReadBytes(labelLen);
        if (labelBytes.Length != labelLen)
            return Fail("weight file is truncated", out error);
        string label = labelLen == 0 ? "" : Encoding.UTF8.GetString(labelBytes);

        // 4. Layout fingerprint — validate BEFORE allocating any tensors!
        // Wave 18 3-way backward compatibility: accept current 608-float (0xc3e0b62f77802cc3),
        // v2 576-float (0xc3ef4af651a12912), and legacy v1 322-float (0x0a87e28dc85c9e5e),
        // rejecting every other (InputSize, Fingerprint) pair before tensor allocation.
        ulong fingerprint = r.ReadUInt64();
        ulong currentFingerprint = NeuralLayoutDescriptor.Fingerprint(NeuralLayoutDescriptor.Build());
        ulong v2Fingerprint = NeuralLayoutDescriptor.V2Fingerprint;
        ulong legacyFingerprint = NeuralLayoutDescriptor.LegacyFingerprint;
        int expectedInputSize;
        if (fingerprint == currentFingerprint)
            expectedInputSize = NeuralObservation.Size;
        else if (fingerprint == v2Fingerprint)
            expectedInputSize = NeuralObservation.V2Size;
        else if (fingerprint == legacyFingerprint)
            expectedInputSize = NeuralObservation.LegacySize;
        else
            return Fail(
                $"layout fingerprint mismatch: file has 0x{fingerprint:x16}, expected 0x{currentFingerprint:x16}, " +
                $"0x{v2Fingerprint:x16}, or legacy 0x{legacyFingerprint:x16}",
                out error);

        // 5-9. Architecture header & flags.
        int inputSize = r.ReadInt32();
        int outputSize = r.ReadInt32();
        int trunkLayerCount = r.ReadInt32();
        int gruHidden = r.ReadInt32();
        uint flags = r.ReadUInt32();

        if (inputSize <= 0 || inputSize > MaxDim)
            return Fail($"implausible v2 input_size: {inputSize}", out error);
        if (inputSize != expectedInputSize)
            return Fail(
                $"v2 input_size {inputSize} does not match contract width {expectedInputSize} for layout fingerprint 0x{fingerprint:x16}",
                out error);
        if (outputSize <= 0 || outputSize > MaxDim)
            return Fail($"implausible v2 output_size: {outputSize}", out error);
        if (trunkLayerCount < 0 || trunkLayerCount > MaxLayers)
            return Fail($"implausible v2 trunk_layer_count: {trunkLayerCount}", out error);
        if (gruHidden <= 0 || gruHidden > MaxDim)
            return Fail($"implausible v2 gru_hidden: {gruHidden}", out error);
        if ((flags & ~KnownV2FlagsMask) != 0)
            return Fail($"unknown v2 flags: 0x{flags:x8}", out error);

        bool skipConcat = (flags & FlagSkipConcat) != 0;

        // Pre-check remaining bytes for obs stats before allocating.
        if (!HasRemainingBytes(stream, 2L * inputSize * sizeof(float)))
            return Fail("weight file is truncated", out error);

        // 10-11. obs_mean & obs_std (strict finite / positive validation).
        var mean = new float[inputSize];
        var std = new float[inputSize];
        var invStd = new float[inputSize];
        for (int i = 0; i < inputSize; i++)
        {
            float m = r.ReadSingle();
            if (!float.IsFinite(m))
                return Fail($"non-finite obs_mean[{i}]", out error);
            mean[i] = m;
        }
        for (int i = 0; i < inputSize; i++)
        {
            float sd = r.ReadSingle();
            if (!float.IsFinite(sd) || sd <= 0f)
                return Fail($"non-finite or non-positive obs_std[{i}]: {sd}", out error);
            std[i] = sd;
            invStd[i] = 1f / (sd < 1e-6f ? 1e-6f : sd);
        }

        // 12. Trunk layers.
        var trunkLayers = new Layer[trunkLayerCount];
        int prev = inputSize;
        for (int li = 0; li < trunkLayerCount; li++)
        {
            Layer? layer = ReadV2Layer(r, stream, prev, $"trunk layer {li}", requireNoneActivation: false, expectedOutSize: null, out error);
            if (layer is null) return null;
            trunkLayers[li] = layer;
            prev = layer.OutSize;
        }

        int trunkOut = prev;
        int gateSize = checked(3 * gruHidden);

        // 13. GRU weights: weight_ih [3*H, trunk_out], weight_hh [3*H, H], bias_ih [3*H], bias_hh [3*H].
        int padTrunkOut = Pad8(trunkOut);
        int padH = Pad8(gruHidden);
        int pad3H = Pad8(gateSize);
        long ihPaddedCount = (long)padTrunkOut * gateSize;
        long hhPaddedCount = (long)padH * gateSize;
        if (ihPaddedCount <= 0 || ihPaddedCount > MaxTensorFloats
            || hhPaddedCount <= 0 || hhPaddedCount > MaxTensorFloats)
            return Fail("GRU weight tensor exceeds maximum allowed size", out error);

        long gruBytesNeeded = ((long)gateSize * trunkOut + (long)gateSize * gruHidden + 2L * gateSize) * sizeof(float);
        if (!HasRemainingBytes(stream, gruBytesNeeded))
            return Fail("weight file is truncated", out error);

        var gruIh = new Layer
        {
            InSize = trunkOut,
            OutSize = gateSize,
            PaddedInSize = padTrunkOut,
            PaddedOutSize = pad3H,
            Act = Activation.None,
            PaddedWeights = new float[ihPaddedCount],
            Biases = new float[pad3H],
        };
        var gruHh = new Layer
        {
            InSize = gruHidden,
            OutSize = gateSize,
            PaddedInSize = padH,
            PaddedOutSize = pad3H,
            Act = Activation.None,
            PaddedWeights = new float[hhPaddedCount],
            Biases = new float[pad3H],
        };

        if (!ReadFiniteMatrix(r, gruIh.PaddedWeights, gateSize, trunkOut, padTrunkOut, "GRU weight_ih", out error))
            return null;
        if (!ReadFiniteMatrix(r, gruHh.PaddedWeights, gateSize, gruHidden, padH, "GRU weight_hh", out error))
            return null;
        if (!ReadFiniteVector(r, gruIh.Biases, gateSize, "GRU bias_ih", out error))
            return null;
        if (!ReadFiniteVector(r, gruHh.Biases, gateSize, "GRU bias_hh", out error))
            return null;

        // 14. Output head layer.
        int headIn = skipConcat ? checked(trunkOut + gruHidden) : gruHidden;
        Layer? headLayer = ReadV2Layer(r, stream, headIn, "output head", requireNoneActivation: true, expectedOutSize: outputSize, out error);
        if (headLayer is null) return null;

        // 15. Strict EOF check — reject any trailing bytes.
        bool hasTrailing = stream.CanSeek ? stream.Position != stream.Length : stream.ReadByte() != -1;
        if (hasTrailing)
            return Fail("weight file has trailing bytes after output head", out error);

        return new PolicyNetwork(
            inputSize, outputSize, fingerprint, trunkLayers, trunkOut,
            gruIh, gruHh, headLayer, gruHidden, skipConcat,
            mean, std, invStd, label);
    }

    private static bool HasRemainingBytes(Stream stream, long needed)
        => !stream.CanSeek || (stream.Length - stream.Position) >= needed;

    private static Layer? ReadV2Layer(BinaryReader r, Stream stream, int inSize, string name,
        bool requireNoneActivation, int? expectedOutSize, out string? error)
    {
        error = null;
        int outSize = r.ReadInt32();
        byte actByte = r.ReadByte();
        if (outSize <= 0 || outSize > MaxDim)
        {
            error = $"{name} has implausible out_size {outSize}";
            return null;
        }
        if (expectedOutSize.HasValue && outSize != expectedOutSize.Value)
        {
            error = $"{name} out_size {outSize} does not match header output_size {expectedOutSize.Value}";
            return null;
        }
        if (actByte > (byte)Activation.Relu)
        {
            error = $"{name} has unknown activation code {actByte}";
            return null;
        }
        var act = (Activation)actByte;
        if (requireNoneActivation && act != Activation.None)
        {
            error = $"{name} must use Activation.None (0), got {actByte}";
            return null;
        }

        int paddedIn = Pad8(inSize);
        int paddedOut = Pad8(outSize);
        long paddedCount = (long)paddedIn * outSize;
        if (paddedCount <= 0 || paddedCount > MaxTensorFloats)
        {
            error = $"{name} weight tensor exceeds maximum allowed size";
            return null;
        }

        long bytesNeeded = ((long)outSize * inSize + outSize) * sizeof(float);
        if (!HasRemainingBytes(stream, bytesNeeded))
        {
            error = "weight file is truncated";
            return null;
        }

        var layer = new Layer
        {
            InSize = inSize,
            OutSize = outSize,
            PaddedInSize = paddedIn,
            PaddedOutSize = paddedOut,
            Act = act,
            PaddedWeights = new float[paddedCount],
            Biases = new float[paddedOut],
        };

        if (!ReadFiniteMatrix(r, layer.PaddedWeights, outSize, inSize, paddedIn, $"{name} weights", out error))
            return null;
        if (!ReadFiniteVector(r, layer.Biases, outSize, $"{name} biases", out error))
            return null;
        return layer;
    }

    private static bool ReadFiniteMatrix(BinaryReader r, float[] dest, int rows, int cols, int stride,
        string name, out string? error)
    {
        error = null;
        for (int o = 0; o < rows; o++)
        {
            int row = o * stride;
            for (int i = 0; i < cols; i++)
            {
                float v = r.ReadSingle();
                if (!float.IsFinite(v))
                {
                    error = $"non-finite value in {name}[{o},{i}]";
                    return false;
                }
                dest[row + i] = v;
            }
        }
        return true;
    }

    private static bool ReadFiniteVector(BinaryReader r, float[] dest, int len, string name, out string? error)
    {
        error = null;
        for (int o = 0; o < len; o++)
        {
            float v = r.ReadSingle();
            if (!float.IsFinite(v))
            {
                error = $"non-finite value in {name}[{o}]";
                return false;
            }
            dest[o] = v;
        }
        return true;
    }

    /// <summary>Load from a path. Returns null (with <paramref name="error"/> set) rather than throwing.</summary>
    public static PolicyNetwork? Load(string path, out string? error)
    {
        if (!File.Exists(path)) { error = $"no weight file at {path}"; return null; }
        try
        {
            using FileStream fs = File.OpenRead(path);
            return Read(fs, out error);
        }
        catch (IOException e) { error = e.Message; return null; }
        catch (UnauthorizedAccessException e) { error = e.Message; return null; }
    }

    /// <summary>
    /// Write a network in the on-disk format (unpadded logical weights), dispatching to v1 or v2 according
    /// to <see cref="IsRecurrent"/>. Byte-identical to the Python exporter's binary layout.
    /// </summary>
    public void Write(Stream stream)
    {
        if (IsRecurrent)
            SaveV2(stream);
        else
            WriteV1(stream);
    }

    private void WriteV1(Stream stream)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(Version1);
        w.Write(Label);
        w.Write(InputSize);
        w.Write(_layers.Length);
        for (int i = 0; i < InputSize; i++) w.Write(_obsMean[i]);
        for (int i = 0; i < InputSize; i++) w.Write(_obsInvStd[i] == 0f ? 1f : 1f / _obsInvStd[i]);
        foreach (Layer l in _layers)
            WriteLayerRecord(w, l);
    }

    /// <summary>
    /// Serialize a v2 recurrent <c>MLP+GRU</c> network in exact <c>.vxpw</c> v2 binary layout (unpadded
    /// row-major float32 tensors). Enforces the exact validated v2 observation contracts (322-float legacy
    /// <c>0x0a87e28dc85c9e5e</c>, 576-float v2 <c>0xc3ef4af651a12912</c>, and 608-float current
    /// <c>0xc3e0b62f77802cc3</c>), matching <see cref="ReadV2"/>.
    /// </summary>
    public void SaveV2(Stream stream, ulong? layoutFingerprintOverride = null)
    {
        if (!IsRecurrent)
            throw new InvalidOperationException("SaveV2 can only serialize a recurrent v2 PolicyNetwork.");

        ulong expectedFp = InputSize switch
        {
            var s when s == NeuralObservation.Size => NeuralLayoutDescriptor.Fingerprint(NeuralLayoutDescriptor.Build()),
            NeuralObservation.V2Size => NeuralLayoutDescriptor.V2Fingerprint,
            NeuralObservation.LegacySize => NeuralLayoutDescriptor.LegacyFingerprint,
            _ => throw new InvalidOperationException(
                $"Unsupported v2 observation width {InputSize}; expected {NeuralObservation.LegacySize}, {NeuralObservation.V2Size}, or {NeuralObservation.Size}."),
        };

        ulong fp = layoutFingerprintOverride ?? (LayoutFingerprint != 0 ? LayoutFingerprint : expectedFp);
        if (!NeuralLayoutDescriptor.IsSupportedV2Contract(InputSize, fp))
            throw new InvalidOperationException(
                $"Refusing to serialize unsupported v2 contract: input_size={InputSize}, layout_fingerprint=0x{fp:x16} " +
                $"(expected 0x{expectedFp:x16} for input_size={InputSize}).");

        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(Version2);
        w.Write(Label);
        w.Write(fp);
        w.Write(InputSize);
        w.Write(OutputSize);
        w.Write(_layers.Length);
        w.Write(GruHiddenSize);
        w.Write(Flags);

        for (int i = 0; i < InputSize; i++) w.Write(_obsMean[i]);
        for (int i = 0; i < InputSize; i++)
            w.Write(_obsStd is not null ? _obsStd[i] : (_obsInvStd[i] == 0f ? 1f : 1f / _obsInvStd[i]));

        foreach (Layer l in _layers)
            WriteLayerRecord(w, l);

        WriteMatrix(w, _gruIh!);
        WriteMatrix(w, _gruHh!);
        for (int o = 0; o < _gruIh!.OutSize; o++) w.Write(_gruIh.Biases[o]);
        for (int o = 0; o < _gruHh!.OutSize; o++) w.Write(_gruHh.Biases[o]);

        WriteLayerRecord(w, _headLayer!);
    }

    /// <summary>Save a v2 recurrent network directly to <paramref name="path"/>.</summary>
    public void SaveV2(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using FileStream fs = File.Create(path);
        SaveV2(fs);
    }

    private static void WriteLayerRecord(BinaryWriter w, Layer l)
    {
        w.Write(l.OutSize);
        w.Write((byte)l.Act);
        WriteMatrix(w, l);
        for (int o = 0; o < l.OutSize; o++)
            w.Write(l.Biases[o]);
    }

    private static void WriteMatrix(BinaryWriter w, Layer l)
    {
        for (int o = 0; o < l.OutSize; o++)
        {
            int row = o * l.PaddedInSize;
            for (int i = 0; i < l.InSize; i++)
                w.Write(l.PaddedWeights[row + i]);
        }
    }

    /// <summary>
    /// A randomly initialised feed-forward v1 network of the requested architecture. Optional
    /// <paramref name="obsMean"/> and <paramref name="obsStd"/> seed non-trivial observation normalisation
    /// statistics for contract fixtures and tests.
    /// </summary>
    public static PolicyNetwork CreateUntrained(int inputSize, int outputSize, int hiddenWidth = 128,
        int hiddenLayers = 2, int seed = 1, float[]? obsMean = null, float[]? obsStd = null,
        string label = "untrained")
    {
        var rng = new Random(seed);
        var layers = new Layer[hiddenLayers + 1];
        int prev = inputSize;
        for (int i = 0; i < hiddenLayers; i++)
        {
            layers[i] = MakeLayer(rng, prev, hiddenWidth, Activation.Tanh, nonZeroBiases: false);
            prev = hiddenWidth;
        }
        layers[hiddenLayers] = MakeLayer(rng, prev, outputSize, Activation.None, nonZeroBiases: false);

        var mean = new float[inputSize];
        var invStd = new float[inputSize];
        if (obsMean is not null)
        {
            if (obsMean.Length != inputSize)
                throw new ArgumentException($"obsMean length {obsMean.Length} != {inputSize}", nameof(obsMean));
            obsMean.CopyTo(mean, 0);
        }
        if (obsStd is not null)
        {
            if (obsStd.Length != inputSize)
                throw new ArgumentException($"obsStd length {obsStd.Length} != {inputSize}", nameof(obsStd));
            for (int i = 0; i < inputSize; i++)
                invStd[i] = MathF.Abs(obsStd[i]) < 1e-6f ? 1f : 1f / obsStd[i];
        }
        else
        {
            for (int i = 0; i < inputSize; i++) invStd[i] = 1f;
        }
        return new PolicyNetwork(layers, mean, invStd, label);
    }

    /// <summary>
    /// A randomly initialised recurrent v2 (<c>MLP + GRU</c>) network of the requested architecture, with
    /// deterministic nonzero weights, independent nonzero <c>bias_ih</c> and <c>bias_hh</c>, and optional
    /// non-trivial observation normalisation statistics for contract fixtures, benchmarks, and tests.
    /// </summary>
    public static PolicyNetwork CreateUntrainedRecurrent(int inputSize, int outputSize, int trunkWidth = 64,
        int trunkLayers = 2, int gruHidden = 32, bool skipConcat = true, int seed = 1,
        float[]? obsMean = null, float[]? obsStd = null, string label = "untrained-recurrent",
        bool nonZeroBiases = true)
    {
        ulong fp = inputSize switch
        {
            var s when s == NeuralObservation.Size => NeuralLayoutDescriptor.Fingerprint(NeuralLayoutDescriptor.Build()),
            NeuralObservation.V2Size => NeuralLayoutDescriptor.V2Fingerprint,
            NeuralObservation.LegacySize => NeuralLayoutDescriptor.LegacyFingerprint,
            _ => throw new ArgumentOutOfRangeException(
                nameof(inputSize), inputSize,
                $"Unsupported recurrent v2 observation width {inputSize}; expected {NeuralObservation.LegacySize}, {NeuralObservation.V2Size}, or {NeuralObservation.Size}."),
        };
        if (outputSize <= 0 || outputSize > MaxDim) throw new ArgumentOutOfRangeException(nameof(outputSize));
        if (trunkLayers < 0 || trunkLayers > MaxLayers) throw new ArgumentOutOfRangeException(nameof(trunkLayers));
        if (gruHidden <= 0 || gruHidden > MaxDim) throw new ArgumentOutOfRangeException(nameof(gruHidden));

        var rng = new Random(seed);
        var trunk = new Layer[trunkLayers];
        int prev = inputSize;
        for (int i = 0; i < trunkLayers; i++)
        {
            trunk[i] = MakeLayer(rng, prev, trunkWidth, Activation.Tanh, nonZeroBiases);
            prev = trunkWidth;
        }

        int trunkOut = prev;
        int gateSize = 3 * gruHidden;
        Layer gruIh = MakeLayer(rng, trunkOut, gateSize, Activation.None, nonZeroBiases, biasScale: 0.25f);
        Layer gruHh = MakeLayer(rng, gruHidden, gateSize, Activation.None, nonZeroBiases, biasScale: 0.25f);

        int headIn = skipConcat ? trunkOut + gruHidden : gruHidden;
        Layer head = MakeLayer(rng, headIn, outputSize, Activation.None, nonZeroBiases, biasScale: 0.20f);

        var mean = new float[inputSize];
        var std = new float[inputSize];
        var invStd = new float[inputSize];
        if (obsMean is not null)
        {
            if (obsMean.Length != inputSize)
                throw new ArgumentException($"obsMean length {obsMean.Length} != {inputSize}", nameof(obsMean));
            obsMean.CopyTo(mean, 0);
        }
        if (obsStd is not null)
        {
            if (obsStd.Length != inputSize)
                throw new ArgumentException($"obsStd length {obsStd.Length} != {inputSize}", nameof(obsStd));
            for (int i = 0; i < inputSize; i++)
            {
                float sd = obsStd[i];
                if (!float.IsFinite(sd) || sd <= 0f)
                    throw new ArgumentOutOfRangeException(nameof(obsStd), $"obsStd[{i}] must be positive finite");
                std[i] = sd;
                invStd[i] = 1f / (sd < 1e-6f ? 1e-6f : sd);
            }
        }
        else
        {
            for (int i = 0; i < inputSize; i++)
            {
                std[i] = 1f;
                invStd[i] = 1f;
            }
        }

        return new PolicyNetwork(
            inputSize, outputSize, fp, trunk, trunkOut,
            gruIh, gruHh, head, gruHidden, skipConcat,
            mean, std, invStd, label);
    }

    private static Layer MakeLayer(Random rng, int inSize, int outSize, Activation act,
        bool nonZeroBiases, float biasScale = 0.25f)
    {
        int paddedIn = Pad8(inSize);
        int paddedOut = Pad8(outSize);
        var l = new Layer
        {
            InSize = inSize,
            OutSize = outSize,
            PaddedInSize = paddedIn,
            PaddedOutSize = paddedOut,
            Act = act,
            PaddedWeights = new float[paddedIn * outSize],
            Biases = new float[paddedOut],
        };
        // Xavier/Glorot uniform, matching the Python side.
        float limit = MathF.Sqrt(6f / (inSize + outSize));
        for (int o = 0; o < outSize; o++)
        {
            int row = o * paddedIn;
            for (int i = 0; i < inSize; i++)
                l.PaddedWeights[row + i] = (float)(rng.NextDouble() * 2.0 - 1.0) * limit;
        }
        if (nonZeroBiases)
        {
            for (int o = 0; o < outSize; o++)
            {
                float b = (float)(rng.NextDouble() * 2.0 - 1.0) * biasScale;
                if (MathF.Abs(b) < 1e-3f) b = b >= 0f ? 0.05f : -0.05f;
                l.Biases[o] = b;
            }
        }
        return l;
    }
}
