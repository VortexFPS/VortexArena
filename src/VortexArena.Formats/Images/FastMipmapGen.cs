using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VortexArena.Formats.Images;

/// <summary>
/// High-throughput AVX2 2×2 box-filter mipmap generator for power-of-two 8-bit images (L8, LA8, RGB8,
/// RGBA8). Generates the full mip chain in-place directly after mip 0 in Godot's exact contiguous
/// <c>Image.CreateFromData(w, h, useMipmaps: true, ...)</c> layout, eliminating Godot's scalar C++
/// <c>Image::generate_mipmaps()</c> copy+filter pass (~15× faster) and simultaneously computing whether
/// any alpha byte is non-opaque so <c>Image.DetectAlpha()</c> can be skipped on RGBA8/LA8 images.
/// </summary>
public static class FastMipmapGen
{
    /// <summary>True when <paramref name="width"/> and <paramref name="height"/> are powers of two &gt;= 2
    /// with 1..4 8-bit channels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool CanGenerate(int width, int height, int channels)
        => width >= 2 && height >= 2
           && (width & (width - 1)) == 0
           && (height & (height - 1)) == 0
           && channels is >= 1 and <= 4;

    /// <summary>Exact total byte length of Godot's contiguous mip chain (mip 0 down to 1×1), or -1 on overflow.</summary>
    public static int ComputeMipChainBytes(int width, int height, int channels)
    {
        if (width <= 0 || height <= 0 || channels <= 0)
            return -1;
        long total = 0;
        int mw = width, mh = height;
        while (true)
        {
            total += (long)mw * mh * channels;
            if (total > int.MaxValue)
                return -1;
            if (mw == 1 && mh == 1)
                break;
            mw = Math.Max(1, mw >> 1);
            mh = Math.Max(1, mh >> 1);
        }
        return (int)total;
    }

    /// <summary>
    /// Generate mip levels 1..N in-place in <paramref name="buffer"/> immediately following mip 0
    /// (which occupies <c>buffer[0 .. width * height * channels]</c>). Sets
    /// <paramref name="allAlphaOpaque"/> to <c>true</c> when every alpha byte in mip 0 is 255 (always
    /// <c>true</c> for L8/RGB8).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static unsafe void GenerateInPlace(
        byte[] buffer, int width, int height, int channels, out bool allAlphaOpaque)
    {
        if (!CanGenerate(width, height, channels))
            throw new ArgumentException($"Unsupported mipmap shape {width}x{height}x{channels}.");
        int needed = ComputeMipChainBytes(width, height, channels);
        if (needed < 0 || buffer.Length < needed)
            throw new ArgumentException($"Buffer too small: {buffer.Length} < {needed}.");

        allAlphaOpaque = true;
        fixed (byte* basePtr = buffer)
        {
            long srcOff = 0;
            int sw = width, sh = height;
            bool firstLevel = true;

            while (sw > 1 || sh > 1)
            {
                int dw = Math.Max(1, sw >> 1);
                int dh = Math.Max(1, sh >> 1);
                long srcBytes = (long)sw * sh * channels;
                long dstOff = srcOff + srcBytes;

                byte* src = basePtr + srcOff;
                byte* dst = basePtr + dstOff;

                if (sw >= 2 && sh >= 2)
                {
                    bool opaque = Downsample2x2(src, dst, sw, sh, dw, dh, channels, trackAlpha: firstLevel);
                    if (firstLevel)
                        allAlphaOpaque = opaque;
                }
                else if (sw >= 2)
                {
                    // 2x1 horizontal downsample (mh == 1)
                    bool opaque = Downsample2x1(src, dst, dw, channels, trackAlpha: firstLevel);
                    if (firstLevel)
                        allAlphaOpaque = opaque;
                }
                else
                {
                    // 1x2 vertical downsample (mw == 1)
                    bool opaque = Downsample1x2(src, dst, dh, channels, trackAlpha: firstLevel);
                    if (firstLevel)
                        allAlphaOpaque = opaque;
                }

                firstLevel = false;
                srcOff = dstOff;
                sw = dw;
                sh = dh;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool Downsample2x2(
        byte* src, byte* dst, int sw, int sh, int dw, int dh, int ch, bool trackAlpha)
    {
        int srcStride = sw * ch;
        int dstStride = dw * ch;

        if (ch == 4)
            return Downsample2x2Rgba(src, dst, srcStride, dstStride, dw, dh, trackAlpha);
        if (ch == 3)
        {
            Downsample2x2Rgb(src, dst, srcStride, dstStride, dw, dh);
            return true;
        }
        if (ch == 1)
        {
            Downsample2x2L8(src, dst, srcStride, dstStride, dw, dh);
            return true;
        }
        return Downsample2x2La8(src, dst, srcStride, dstStride, dw, dh, trackAlpha);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool Downsample2x2Rgba(
        byte* src, byte* dst, int srcStride, int dstStride, int dw, int dh, bool trackAlpha)
    {
        bool opaque = true;
        if (Avx2.IsSupported && dw >= 8)
        {
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<ushort> two = Vector256.Create((ushort)2);
            Vector256<byte> alphaAnd = Vector256.Create((byte)255);

            for (int y = 0; y < dh; y++)
            {
                byte* r0 = src + (long)(y * 2) * srcStride;
                byte* r1 = r0 + srcStride;
                byte* dRow = dst + (long)y * dstStride;

                int x = 0;
                for (; x + 8 <= dw; x += 8)
                {
                    int sOff = x * 8; // 2*x pixels * 4 bytes
                    Vector256<byte> v0a = *(Vector256<byte>*)(r0 + sOff);
                    Vector256<byte> v0b = *(Vector256<byte>*)(r0 + sOff + 32);
                    Vector256<byte> v1a = *(Vector256<byte>*)(r1 + sOff);
                    Vector256<byte> v1b = *(Vector256<byte>*)(r1 + sOff + 32);

                    if (trackAlpha)
                        alphaAnd = Avx2.And(alphaAnd, Avx2.And(Avx2.And(v0a, v0b), Avx2.And(v1a, v1b)));

                    Vector256<ushort> s01_45 = Avx2.Add(
                        Avx2.UnpackLow(v0a, zero).AsUInt16(),
                        Avx2.UnpackLow(v1a, zero).AsUInt16());
                    Vector256<ushort> s23_67 = Avx2.Add(
                        Avx2.UnpackHigh(v0a, zero).AsUInt16(),
                        Avx2.UnpackHigh(v1a, zero).AsUInt16());
                    Vector256<ushort> evenA = Avx2.UnpackLow(s01_45.AsUInt64(), s23_67.AsUInt64()).AsUInt16();
                    Vector256<ushort> oddA  = Avx2.UnpackHigh(s01_45.AsUInt64(), s23_67.AsUInt64()).AsUInt16();
                    Vector256<ushort> avgA  = Avx2.ShiftRightLogical(Avx2.Add(Avx2.Add(evenA, oddA), two), 2);

                    Vector256<ushort> t01_45 = Avx2.Add(
                        Avx2.UnpackLow(v0b, zero).AsUInt16(),
                        Avx2.UnpackLow(v1b, zero).AsUInt16());
                    Vector256<ushort> t23_67 = Avx2.Add(
                        Avx2.UnpackHigh(v0b, zero).AsUInt16(),
                        Avx2.UnpackHigh(v1b, zero).AsUInt16());
                    Vector256<ushort> evenB = Avx2.UnpackLow(t01_45.AsUInt64(), t23_67.AsUInt64()).AsUInt16();
                    Vector256<ushort> oddB  = Avx2.UnpackHigh(t01_45.AsUInt64(), t23_67.AsUInt64()).AsUInt16();
                    Vector256<ushort> avgB  = Avx2.ShiftRightLogical(Avx2.Add(Avx2.Add(evenB, oddB), two), 2);

                    Vector256<byte> packed = Avx2.PackUnsignedSaturate(avgA.AsInt16(), avgB.AsInt16());
                    Vector256<byte> ordered = Avx2.Permute4x64(packed.AsUInt64(), 0b11_01_10_00).AsByte();
                    *(Vector256<byte>*)(dRow + x * 4) = ordered;
                }
            }

            if (trackAlpha)
            {
                uint mask = (uint)Avx2.MoveMask(Avx2.CompareEqual(alphaAnd, Vector256.Create((byte)255)));
                opaque = (mask & 0x88888888u) == 0x88888888u;
            }
            return opaque;
        }

        byte aAcc = 255;
        for (int y = 0; y < dh; y++)
        {
            byte* r0 = src + (long)(y * 2) * srcStride;
            byte* r1 = r0 + srcStride;
            byte* dRow = dst + (long)y * dstStride;
            for (int x = 0; x < dw; x++)
            {
                int s = x * 8;
                int d = x * 4;
                if (trackAlpha)
                    aAcc &= (byte)(r0[s + 3] & r0[s + 7] & r1[s + 3] & r1[s + 7]);
                dRow[d]     = (byte)((r0[s]     + r0[s + 4] + r1[s]     + r1[s + 4] + 2) >> 2);
                dRow[d + 1] = (byte)((r0[s + 1] + r0[s + 5] + r1[s + 1] + r1[s + 5] + 2) >> 2);
                dRow[d + 2] = (byte)((r0[s + 2] + r0[s + 6] + r1[s + 2] + r1[s + 6] + 2) >> 2);
                dRow[d + 3] = (byte)((r0[s + 3] + r0[s + 7] + r1[s + 3] + r1[s + 7] + 2) >> 2);
            }
        }
        return !trackAlpha || aAcc == 255;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void Downsample2x2Rgb(
        byte* src, byte* dst, int srcStride, int dstStride, int dw, int dh)
    {
        if (Avx2.IsSupported && dw >= 8)
        {
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<ushort> two = Vector256.Create((ushort)2);
            Vector256<byte> shufEven = Vector256.Create(
                (byte)0, 1, 2, 0x80, 6, 7, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
                (byte)0, 1, 2, 0x80, 6, 7, 8, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            Vector256<byte> shufOdd = Vector256.Create(
                (byte)3, 4, 5, 0x80, 9, 10, 11, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
                (byte)3, 4, 5, 0x80, 9, 10, 11, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            Vector256<byte> shufOut = Vector256.Create(
                (byte)0, 1, 2, 4, 5, 6, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
                (byte)0, 1, 2, 4, 5, 6, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);

            int vecLimit = dw - 4; // guarantees 16-byte loads and 8-byte stores stay strictly inside each row
            for (int y = 0; y < dh; y++)
            {
                byte* r0 = src + (long)(y * 2) * srcStride;
                byte* r1 = r0 + srcStride;
                byte* dRow = dst + (long)y * dstStride;

                int x = 0;
                for (; x < vecLimit; x += 4)
                {
                    int sOff = x * 6;
                    Vector256<byte> p0 = Vector256.Create(
                        *(Vector128<byte>*)(r0 + sOff),
                        *(Vector128<byte>*)(r0 + sOff + 12));
                    Vector256<byte> p1 = Vector256.Create(
                        *(Vector128<byte>*)(r1 + sOff),
                        *(Vector128<byte>*)(r1 + sOff + 12));

                    Vector256<ushort> e0 = Avx2.UnpackLow(Avx2.Shuffle(p0, shufEven), zero).AsUInt16();
                    Vector256<ushort> o0 = Avx2.UnpackLow(Avx2.Shuffle(p0, shufOdd), zero).AsUInt16();
                    Vector256<ushort> e1 = Avx2.UnpackLow(Avx2.Shuffle(p1, shufEven), zero).AsUInt16();
                    Vector256<ushort> o1 = Avx2.UnpackLow(Avx2.Shuffle(p1, shufOdd), zero).AsUInt16();

                    Vector256<ushort> avg = Avx2.ShiftRightLogical(
                        Avx2.Add(Avx2.Add(Avx2.Add(e0, o0), Avx2.Add(e1, o1)), two), 2);
                    Vector256<byte> packed = Avx2.PackUnsignedSaturate(avg.AsInt16(), zero.AsInt16());
                    Vector256<byte> comp = Avx2.Shuffle(packed, shufOut);

                    int dOff = x * 3;
                    *(ulong*)(dRow + dOff) = comp.GetLower().AsUInt64().GetElement(0);
                    *(ulong*)(dRow + dOff + 6) = comp.GetUpper().AsUInt64().GetElement(0);
                }

                for (; x < dw; x++)
                {
                    int s = x * 6;
                    int d = x * 3;
                    dRow[d]     = (byte)((r0[s]     + r0[s + 3] + r1[s]     + r1[s + 3] + 2) >> 2);
                    dRow[d + 1] = (byte)((r0[s + 1] + r0[s + 4] + r1[s + 1] + r1[s + 4] + 2) >> 2);
                    dRow[d + 2] = (byte)((r0[s + 2] + r0[s + 5] + r1[s + 2] + r1[s + 5] + 2) >> 2);
                }
            }
            return;
        }

        for (int y = 0; y < dh; y++)
        {
            byte* r0 = src + (long)(y * 2) * srcStride;
            byte* r1 = r0 + srcStride;
            byte* dRow = dst + (long)y * dstStride;
            for (int x = 0; x < dw; x++)
            {
                int s = x * 6;
                int d = x * 3;
                dRow[d]     = (byte)((r0[s]     + r0[s + 3] + r1[s]     + r1[s + 3] + 2) >> 2);
                dRow[d + 1] = (byte)((r0[s + 1] + r0[s + 4] + r1[s + 1] + r1[s + 4] + 2) >> 2);
                dRow[d + 2] = (byte)((r0[s + 2] + r0[s + 5] + r1[s + 2] + r1[s + 5] + 2) >> 2);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void Downsample2x2L8(
        byte* src, byte* dst, int srcStride, int dstStride, int dw, int dh)
    {
        if (Avx2.IsSupported && dw >= 16)
        {
            Vector256<byte> zero = Vector256<byte>.Zero;
            Vector256<ushort> two = Vector256.Create((ushort)2);

            for (int y = 0; y < dh; y++)
            {
                byte* r0 = src + (long)(y * 2) * srcStride;
                byte* r1 = r0 + srcStride;
                byte* dRow = dst + (long)y * dstStride;

                for (int x = 0; x + 16 <= dw; x += 16)
                {
                    Vector256<byte> v0 = *(Vector256<byte>*)(r0 + x * 2);
                    Vector256<byte> v1 = *(Vector256<byte>*)(r1 + x * 2);
                    Vector256<ushort> sLo = Avx2.Add(
                        Avx2.UnpackLow(v0, zero).AsUInt16(),
                        Avx2.UnpackLow(v1, zero).AsUInt16());
                    Vector256<ushort> sHi = Avx2.Add(
                        Avx2.UnpackHigh(v0, zero).AsUInt16(),
                        Avx2.UnpackHigh(v1, zero).AsUInt16());
                    Vector256<ushort> hSum = Avx2.HorizontalAdd(sLo.AsInt16(), sHi.AsInt16()).AsUInt16();
                    Vector256<ushort> avg = Avx2.ShiftRightLogical(Avx2.Add(hSum, two), 2);
                    Vector256<byte> packed = Avx2.PackUnsignedSaturate(avg.AsInt16(), zero.AsInt16());
                    Vector256<byte> ordered = Avx2.Permute4x64(packed.AsUInt64(), 0b11_01_10_00).AsByte();
                    *(Vector128<byte>*)(dRow + x) = ordered.GetLower();
                }
            }
            return;
        }

        for (int y = 0; y < dh; y++)
        {
            byte* r0 = src + (long)(y * 2) * srcStride;
            byte* r1 = r0 + srcStride;
            byte* dRow = dst + (long)y * dstStride;
            for (int x = 0; x < dw; x++)
            {
                int s = x * 2;
                dRow[x] = (byte)((r0[s] + r0[s + 1] + r1[s] + r1[s + 1] + 2) >> 2);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe bool Downsample2x2La8(
        byte* src, byte* dst, int srcStride, int dstStride, int dw, int dh, bool trackAlpha)
    {
        byte aAcc = 255;
        for (int y = 0; y < dh; y++)
        {
            byte* r0 = src + (long)(y * 2) * srcStride;
            byte* r1 = r0 + srcStride;
            byte* dRow = dst + (long)y * dstStride;
            for (int x = 0; x < dw; x++)
            {
                int s = x * 4;
                int d = x * 2;
                if (trackAlpha)
                    aAcc &= (byte)(r0[s + 1] & r0[s + 3] & r1[s + 1] & r1[s + 3]);
                dRow[d]     = (byte)((r0[s]     + r0[s + 2] + r1[s]     + r1[s + 2] + 2) >> 2);
                dRow[d + 1] = (byte)((r0[s + 1] + r0[s + 3] + r1[s + 1] + r1[s + 3] + 2) >> 2);
            }
        }
        return !trackAlpha || aAcc == 255;
    }

    private static unsafe bool Downsample2x1(byte* src, byte* dst, int dw, int ch, bool trackAlpha)
    {
        byte aAcc = 255;
        for (int x = 0; x < dw; x++)
        {
            int s0 = (x * 2) * ch;
            int s1 = s0 + ch;
            int d = x * ch;
            for (int c = 0; c < ch; c++)
                dst[d + c] = (byte)((src[s0 + c] + src[s1 + c] + 1) >> 1);
            if (trackAlpha && (ch == 4 || ch == 2))
                aAcc &= (byte)(src[s0 + ch - 1] & src[s1 + ch - 1]);
        }
        return !trackAlpha || aAcc == 255;
    }

    private static unsafe bool Downsample1x2(byte* src, byte* dst, int dh, int ch, bool trackAlpha)
    {
        byte aAcc = 255;
        for (int y = 0; y < dh; y++)
        {
            int s0 = (y * 2) * ch;
            int s1 = s0 + ch;
            int d = y * ch;
            for (int c = 0; c < ch; c++)
                dst[d + c] = (byte)((src[s0 + c] + src[s1 + c] + 1) >> 1);
            if (trackAlpha && (ch == 4 || ch == 2))
                aAcc &= (byte)(src[s0 + ch - 1] & src[s1 + ch - 1]);
        }
        return !trackAlpha || aAcc == 255;
    }
}
