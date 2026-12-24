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
/// The learned locomotion policy: a small feed-forward network, its weights loaded from a file the Python
/// trainer exports.
///
/// <para><b>Why a hand-written evaluator and not ONNX Runtime.</b> The network is tens to hundreds of thousands
/// of weights. ONNX Runtime would add a ~15 MB native dependency per platform to evaluate three or four
/// matrix-vector products. The dedicated server has to build from a bare <c>git clone</c> (the same constraint
/// that drove the <c>Conductor.Protocol</c> vendoring decision in <c>VortexArena.Net.csproj</c>), so the
/// shipping game carries no ML runtime at all: a weight file and this class.</para>
///
/// <para><b>SIMD hot path (O8).</b> Each layer's rows are zero-padded to an 8-float boundary at load time
/// (e.g. 322 -&gt; 328) so the inner GEMV loop has zero scalar tail, uses 4-row unrolled
/// <see cref="Vector256{T}"/> + <see cref="Fma.MultiplyAdd"/> on x86-64 (with <see cref="AdvSimd.Arm64"/> and
/// portable <see cref="Vector{T}"/> fallbacks), vectorizes observation normalization, and evaluates
/// <c>tanh</c> via a 13/12 rational minimax polynomial (&lt;3e-7 max float32 error across the real line).</para>
///
/// <para><b>Shared weights, per-bot activations.</b> One instance serves every bot on the server; only the
/// activation buffers (<see cref="Scratch"/>) are per-caller, so the evaluator is stateless and thread-safe
/// for concurrent reads.</para>
/// </summary>
public sealed class PolicyNetwork
{
    /// <summary>File magic: "VXPW".</summary>
    private const uint Magic = 0x57505856;

    /// <summary>On-disk layout version. The Python exporter writes the same constant; a mismatch is fatal to the load, not to the server.</summary>
    public const int Version = 1;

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

    private readonly Layer[] _layers;
    private readonly int _paddedInputSize;

    /// <summary>Per-input mean (padded to <see cref="_paddedInputSize"/> with zeros), from the trainer's running normaliser.</summary>
    private readonly float[] _obsMean;

    /// <summary>Per-input reciprocal standard deviation (padded to <see cref="_paddedInputSize"/> with zeros).</summary>
    private readonly float[] _obsInvStd;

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
            return n;
        }
    }

    /// <summary>Widest logical layer, so callers can inspect the network width.</summary>
    public int MaxLayerWidth
    {
        get
        {
            int m = InputSize;
            foreach (Layer l in _layers) if (l.OutSize > m) m = l.OutSize;
            return m;
        }
    }

    private PolicyNetwork(Layer[] layers, float[] obsMean, float[] obsInvStd, string label)
    {
        _layers = layers;
        InputSize = layers[0].InSize;
        OutputSize = layers[^1].OutSize;
        _paddedInputSize = Pad8(InputSize);
        _obsMean = new float[_paddedInputSize];
        _obsInvStd = new float[_paddedInputSize];
        obsMean.AsSpan(0, InputSize).CopyTo(_obsMean);
        obsInvStd.AsSpan(0, InputSize).CopyTo(_obsInvStd);
        Label = label;
    }

    /// <summary>
    /// Per-caller activation buffers, padded to an 8-float boundary for branchless SIMD access. One per bot
    /// (or one per thread in the trainer); never share across concurrent <see cref="Evaluate"/> calls.
    /// </summary>
    public sealed class Scratch
    {
        internal readonly float[] A;
        internal readonly float[] B;
        public Scratch(PolicyNetwork net)
        {
            int w = Pad8(net.MaxLayerWidth);
            A = new float[w];
            B = new float[w];
        }
    }

    /// <summary>
    /// Run the forward pass. <paramref name="observation"/> is raw (un-normalised); normalisation happens
    /// here using the statistics baked into the weight file, so the caller never has to keep them in step.
    /// Writes <see cref="OutputSize"/> values to <paramref name="output"/>.
    /// </summary>
    public void Evaluate(ReadOnlySpan<float> observation, Scratch scratch, Span<float> output)
    {
        if (observation.Length != InputSize)
            throw new ArgumentException($"observation is {observation.Length} floats, weights expect {InputSize}", nameof(observation));
        if (output.Length < OutputSize)
            throw new ArgumentException($"output needs {OutputSize} floats", nameof(output));

        float[] cur = scratch.A, next = scratch.B;

        NormalizeObservation(observation, _obsMean, _obsInvStd, InputSize, _paddedInputSize, cur);

        for (int li = 0; li < _layers.Length; li++)
        {
            Layer l = _layers[li];
            Forward(l, cur, next);
            (cur, next) = (next, cur);
        }

        cur.AsSpan(0, OutputSize).CopyTo(output);
    }

    /// <summary>
    /// Pure scalar reference forward pass using <see cref="MathF.Tanh"/> directly. Used by tests and
    /// diagnostics to verify the SIMD evaluator stays within &lt;1e-5 of scalar reference.
    /// </summary>
    public void EvaluateScalarReference(ReadOnlySpan<float> observation, Span<float> output)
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
            Layer l = _layers[li];
            int inSize = l.InSize, outSize = l.OutSize, stride = l.PaddedInSize;
            float[] w = l.PaddedWeights;
            float[] b = l.Biases;
            for (int o = 0; o < outSize; o++)
            {
                int row = o * stride;
                float sum = b[o];
                for (int i = 0; i < inSize; i++)
                    sum += w[row + i] * cur[i];
                next[o] = l.Act switch
                {
                    Activation.Tanh => MathF.Tanh(sum),
                    Activation.Relu => sum > 0f ? sum : 0f,
                    _ => sum,
                };
            }
            (cur, next) = (next, cur);
        }

        cur.AsSpan(0, OutputSize).CopyTo(output);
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
            Vector128<float> lo4 = Dot4AvxFma(ref wRef, ref inRef, (nuint)o * stride, stride);
            Vector128<float> hi4 = Dot4AvxFma(ref wRef, ref inRef, (nuint)(o + 4) * stride, stride);
            Vector256<float> sum8 = Avx.Add(Vector256.Create(lo4, hi4), Vector256.LoadUnsafe(ref bRef, (nuint)o));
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
        {
            Vector256<float> x = Vector256.LoadUnsafe(ref outRef, (nuint)i);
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
            y = Avx.Min(Avx.Max(y, TanhOneNeg256), TanhOnePos256);
            y.StoreUnsafe(ref outRef, (nuint)i);
        }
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ApplyTanhArm64(ref float outRef, int outSize)
    {
        Vector128<float> cNeg = Vector128.Create(-9f);
        Vector128<float> cPos = Vector128.Create(9f);
        Vector128<float> oNeg = Vector128.Create(-1f);
        Vector128<float> oPos = Vector128.Create(1f);
        Vector128<float> a13 = Vector128.Create(-2.76076847742355e-16f);
        Vector128<float> a11 = Vector128.Create(2.00018790482477e-13f);
        Vector128<float> a9 = Vector128.Create(-8.60467152213735e-11f);
        Vector128<float> a7 = Vector128.Create(5.12229709037114e-08f);
        Vector128<float> a5 = Vector128.Create(1.48572235717979e-05f);
        Vector128<float> a3 = Vector128.Create(6.37261928875436e-04f);
        Vector128<float> a1 = Vector128.Create(4.89352455891786e-03f);
        Vector128<float> b6 = Vector128.Create(1.19825839466702e-06f);
        Vector128<float> b4 = Vector128.Create(1.18534705686654e-04f);
        Vector128<float> b2 = Vector128.Create(2.26843463243900e-03f);
        Vector128<float> b0 = Vector128.Create(4.89352518554385e-03f);

        int i = 0;
        for (; i <= outSize - 4; i += 4)
        {
            Vector128<float> x = AdvSimd.Min(AdvSimd.Max(Vector128.LoadUnsafe(ref outRef, (nuint)i), cNeg), cPos);
            Vector128<float> x2 = AdvSimd.Multiply(x, x);

            Vector128<float> p = AdvSimd.FusedMultiplyAdd(a11, a13, x2);
            p = AdvSimd.FusedMultiplyAdd(a9, p, x2);
            p = AdvSimd.FusedMultiplyAdd(a7, p, x2);
            p = AdvSimd.FusedMultiplyAdd(a5, p, x2);
            p = AdvSimd.FusedMultiplyAdd(a3, p, x2);
            p = AdvSimd.FusedMultiplyAdd(a1, p, x2);
            p = AdvSimd.Multiply(x, p);

            Vector128<float> q = AdvSimd.FusedMultiplyAdd(b4, b6, x2);
            q = AdvSimd.FusedMultiplyAdd(b2, q, x2);
            q = AdvSimd.FusedMultiplyAdd(b0, q, x2);

            Vector128<float> y = AdvSimd.Min(AdvSimd.Max(AdvSimd.Arm64.Divide(p, q), oNeg), oPos);
            y.StoreUnsafe(ref outRef, (nuint)i);
        }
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
    /// Read a weight file. Returns null for anything malformed. Null means "fall back to the classic steer
    /// and log once", never an exception into the server tick: a bad weight file must not stop a match.
    /// </summary>
    public static PolicyNetwork? Read(Stream stream, out string? error)
    {
        error = null;
        try
        {
            using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (r.ReadUInt32() != Magic) { error = "not a policy weight file"; return null; }
            int version = r.ReadInt32();
            if (version != Version) { error = $"weight file version {version}, this build reads {Version}"; return null; }

            string label = r.ReadString();
            int inputSize = r.ReadInt32();
            int layerCount = r.ReadInt32();
            if (inputSize <= 0 || inputSize > 8192 || layerCount <= 0 || layerCount > 16)
            {
                error = $"implausible architecture: {inputSize} inputs, {layerCount} layers";
                return null;
            }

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
                if (outSize <= 0 || outSize > 8192) { error = $"layer {li} has {outSize} outputs"; return null; }

                int paddedIn = Pad8(prev);
                int paddedOut = Pad8(outSize);
                long paddedCount = (long)paddedIn * outSize;
                if (paddedCount <= 0 || paddedCount > int.MaxValue)
                {
                    error = $"layer {li} is too large";
                    return null;
                }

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
        catch (EndOfStreamException) { error = "weight file is truncated"; return null; }
        catch (IOException e) { error = e.Message; return null; }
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
    /// Write a network in the on-disk format (unpadded logical weights). Identical to the Python exporter's
    /// binary layout.
    /// </summary>
    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(Version);
        w.Write(Label);
        w.Write(InputSize);
        w.Write(_layers.Length);
        for (int i = 0; i < InputSize; i++) w.Write(_obsMean[i]);
        for (int i = 0; i < InputSize; i++) w.Write(_obsInvStd[i] == 0f ? 1f : 1f / _obsInvStd[i]);
        foreach (Layer l in _layers)
        {
            w.Write(l.OutSize);
            w.Write((byte)l.Act);
            for (int o = 0; o < l.OutSize; o++)
            {
                int row = o * l.PaddedInSize;
                for (int i = 0; i < l.InSize; i++)
                    w.Write(l.PaddedWeights[row + i]);
            }
            for (int o = 0; o < l.OutSize; o++)
                w.Write(l.Biases[o]);
        }
    }

    /// <summary>
    /// A randomly initialised network of the requested architecture. Optional <paramref name="obsMean"/> and
    /// <paramref name="obsStd"/> seed non-trivial observation normalisation statistics for contract fixtures
    /// and tests.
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
            layers[i] = MakeLayer(rng, prev, hiddenWidth, Activation.Tanh);
            prev = hiddenWidth;
        }
        layers[hiddenLayers] = MakeLayer(rng, prev, outputSize, Activation.None);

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

    private static Layer MakeLayer(Random rng, int inSize, int outSize, Activation act)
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
        return l;
    }
}
