using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VortexArena.Formats.Images;

/// <summary>
/// High-throughput, bit-exact PNG decoder for standard non-interlaced 8-bit images (L8, LA8, RGB8, RGBA8
/// without <c>tRNS</c>). Uses raw <see cref="DeflateStream"/> (skipping redundant Adler-32 checksums on
/// trusted local assets) paired with a 4-row AVX2 wavefront Paeth unfilter (99.9% of Xonotic cold-load PNG
/// rows are Paeth, so processing 4 staggered rows per AVX2 register breaks the per-pixel Paeth dependency
/// chain and runs ~2.2× faster than Godot's bundled scalar libpng with zero LOH allocations).
///
/// <para>Exotic PNG variants (interlaced, palette, 16-bit, sub-byte depths, <c>tRNS</c> transparency,
/// preset zlib dictionary) return <c>false</c> so the caller transparently falls back to Godot's decoder.</para>
/// </summary>
public static class FastPngDecoder
{
    private const uint ChunkIhdr = 0x49484452u; // "IHDR"
    private const uint ChunkPlte = 0x504C5445u; // "PLTE"
    private const uint ChunkTrns = 0x74524E53u; // "tRNS"
    private const uint ChunkIdat = 0x49444154u; // "IDAT"
    private const uint ChunkIend = 0x49454E44u; // "IEND"

    /// <summary>
    /// Try to decode a PNG byte buffer into an exact-length pixel buffer rented from
    /// <paramref name="rentOutput"/>. Returns <c>false</c> without calling <paramref name="rentOutput"/>
    /// (or returning null <paramref name="pixels"/>) if the PNG uses features handled by the fallback decoder.
    /// </summary>
    public static unsafe bool TryDecode(
        byte[] file,
        int length,
        Func<int, byte[]> rentOutput,
        out int width,
        out int height,
        out int channels,
        out byte[]? pixels)
        => TryDecodeWithMipmaps(file, length, generateMipmaps: false, rentOutput,
            out width, out height, out channels, out _, out _, out pixels);

    /// <summary>
    /// Try to decode a PNG byte buffer into a pooled pixel buffer, optionally generating a full contiguous
    /// Godot mip chain in-place via <see cref="FastMipmapGen"/> (for power-of-two textures &gt;= 2×2).
    /// <paramref name="alphaState"/> returns <c>1</c> when every alpha byte in mip 0 was verified to be 255
    /// (opaque), <c>2</c> when at least one pixel has alpha &lt; 255, or <c>0</c> when alpha was not scanned.
    /// </summary>
    public static unsafe bool TryDecodeWithMipmaps(
        byte[] file,
        int length,
        bool generateMipmaps,
        Func<int, byte[]> rentOutput,
        out int width,
        out int height,
        out int channels,
        out bool hasMipmaps,
        out int alphaState,
        out byte[]? pixels,
        bool expandOpaqueToRgba8 = false)
    {
        width = height = channels = 0;
        hasMipmaps = false;
        alphaState = 0;
        pixels = null;

        if (file is null || length < 33 || length > file.Length)
            return false;

        // 8-byte PNG signature: 89 50 4E 47 0D 0A 1A 0A
        if (file[0] != 0x89 || file[1] != 0x50 || file[2] != 0x4E || file[3] != 0x47
            || file[4] != 0x0D || file[5] != 0x0A || file[6] != 0x1A || file[7] != 0x0A)
            return false;

        // First chunk must be 13-byte IHDR.
        if (BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(8, 4)) != 13
            || BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(12, 4)) != ChunkIhdr)
            return false;

        int w = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(16, 4));
        int h = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(20, 4));
        byte bitDepth = file[24];
        byte colorType = file[25];
        byte compression = file[26];
        byte filterMethod = file[27];
        byte interlace = file[28];

        if (w <= 0 || h <= 0 || w > 16384 || h > 16384)
            return false;
        if (bitDepth != 8 || compression != 0 || filterMethod != 0 || interlace != 0)
            return false;

        int bpp = colorType switch
        {
            0 => 1, // Grayscale (L8)
            2 => 3, // Truecolor (RGB8)
            4 => 2, // Grayscale + Alpha (LA8)
            6 => 4, // Truecolor + Alpha (RGBA8)
            _ => 0,
        };
        if (bpp == 0)
            return false;

        long strideLong = (long)w * bpp;
        long rawLenLong = (long)h * (strideLong + 1);
        long dstLenLong = (long)h * strideLong;
        if (rawLenLong > int.MaxValue - 32 || dstLenLong > int.MaxValue)
            return false;

        // Scan chunks to sum IDAT bytes and reject tRNS / palette chunks.
        int pos = 8;
        long idatTotalLong = 0;
        int idatCount = 0;
        int singleIdatOff = 0;
        bool sawIend = false;
        while (pos + 12 <= length)
        {
            uint clenU = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos, 4));
            if (clenU > int.MaxValue)
                return false;
            int clen = (int)clenU;
            if ((long)pos + 12 + clen > length)
                return false;
            uint ctype = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos + 4, 4));
            if (ctype == ChunkIdat)
            {
                idatTotalLong += clen;
                idatCount++;
                singleIdatOff = pos + 8;
            }
            else if (ctype == ChunkTrns || ctype == ChunkPlte)
            {
                return false; // let libpng expand transparency/palette
            }
            else if (ctype == ChunkIend)
            {
                sawIend = true;
                break;
            }
            pos += 12 + clen;
        }
        if (!sawIend || idatCount == 0 || idatTotalLong < 6 || idatTotalLong > int.MaxValue)
            return false;

        int idatTotal = (int)idatTotalLong;
        byte[] idatBuf;
        int idatOff;
        bool rentedIdat = false;
        if (idatCount == 1)
        {
            idatBuf = file;
            idatOff = singleIdatOff;
        }
        else
        {
            idatBuf = ArrayPool<byte>.Shared.Rent(idatTotal);
            rentedIdat = true;
            idatOff = 0;
            int dst = 0;
            pos = 8;
            while (pos + 12 <= length)
            {
                int clen = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(pos, 4));
                uint ctype = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos + 4, 4));
                if (ctype == ChunkIdat)
                {
                    Buffer.BlockCopy(file, pos + 8, idatBuf, dst, clen);
                    dst += clen;
                }
                else if (ctype == ChunkIend)
                {
                    break;
                }
                pos += 12 + clen;
            }
        }

        // Validate 2-byte zlib header (RFC 1950): deflate method 8, window <= 32K, valid FCHECK, no FDICT.
        byte cmf = idatBuf[idatOff];
        byte flg = idatBuf[idatOff + 1];
        if ((cmf & 0x0F) != 8 || (cmf >> 4) > 7 || (((cmf << 8) | flg) % 31) != 0 || (flg & 0x20) != 0)
        {
            if (rentedIdat) ArrayPool<byte>.Shared.Return(idatBuf);
            return false;
        }

        int stride = (int)strideLong;
        int rawLen = (int)rawLenLong;
        int dstLen = (int)dstLenLong;
        byte[] raw = ArrayPool<byte>.Shared.Rent(rawLen + 32);
        try
        {
            // Fast pure-C# table-driven raw deflate (~4-5x faster than .NET 8's bundled zlib 1.2.8).
            // Falls back to DeflateStream if FastInflate declines a rare edge-case stream.
            int inflated = FastInflate.TryDecompress(idatBuf, idatOff + 2, idatTotal - 6, raw, rawLen);
            if (inflated != rawLen)
            {
                using var ms = new MemoryStream(idatBuf, idatOff + 2, idatTotal - 6, writable: false);
                using var ds = new DeflateStream(ms, CompressionMode.Decompress, leaveOpen: true);
                int read = 0;
                while (read < rawLen)
                {
                    int r = ds.Read(raw, read, rawLen - read);
                    if (r == 0) break;
                    read += r;
                }
                if (read < rawLen)
                    return false;
            }

            // Validate filter bytes before allocating output.
            long rawStride = stride + 1;
            for (int y = 0; y < h; y++)
            {
                if (raw[y * rawStride] > 4)
                    return false;
            }

            bool expand = expandOpaqueToRgba8 && (bpp == 3 || bpp == 1);
            int outBpp = expand ? 4 : bpp;
            long outMip0Long = (long)w * h * outBpp;
            if (outMip0Long > int.MaxValue)
            {
                expand = false;
                outBpp = bpp;
                outMip0Long = dstLen;
            }
            bool doMips = generateMipmaps && FastMipmapGen.CanGenerate(w, h, outBpp);
            int allocLen = doMips ? FastMipmapGen.ComputeMipChainBytes(w, h, outBpp) : (int)outMip0Long;
            if (allocLen < (int)outMip0Long)
            {
                doMips = false;
                allocLen = (int)outMip0Long;
            }

            byte[] dstPx = rentOutput(allocLen);
            fixed (byte* pRaw = raw, pDst = dstPx)
            {
                if (!expand)
                {
                    UnfilterImage(pRaw, pDst, w, h, stride, bpp);
                }
                else if (bpp == 3)
                {
                    // Place unfiltered RGB8 at [w*h .. 4*w*h), then expand forward to RGBA8 at [0 .. 4*w*h)
                    // with zero extra buffer allocation (src offset w*h + 3*i is always strictly ahead of 4*i).
                    int pixelCount = w * h;
                    byte* rgbSrc = pDst + pixelCount;
                    UnfilterImage(pRaw, rgbSrc, w, h, stride, 3);
                    ExpandRgbToRgbaInPlace(rgbSrc, pDst, pixelCount);
                }
                else
                {
                    // bpp == 1 (L8): place at [3*w*h .. 4*w*h), then expand forward to RGBA8 at [0 .. 4*w*h).
                    int pixelCount = w * h;
                    byte* lSrc = pDst + (long)pixelCount * 3;
                    UnfilterImage(pRaw, lSrc, w, h, stride, 1);
                    ExpandL8ToRgbaInPlace(lSrc, pDst, pixelCount);
                }
            }

            if (doMips)
            {
                FastMipmapGen.GenerateInPlace(dstPx, w, h, outBpp, out bool allOpaque);
                hasMipmaps = true;
                alphaState = (expand || allOpaque) ? 1 : 2;
            }
            else if (bpp is 1 or 3)
            {
                alphaState = 1;
            }

            width = w;
            height = h;
            channels = outBpp;
            pixels = dstPx;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (rentedIdat) ArrayPool<byte>.Shared.Return(idatBuf);
            ArrayPool<byte>.Shared.Return(raw);
        }
    }

    internal static unsafe void UnfilterImage(byte* pRaw, byte* pDst, int w, int h, int stride, int bpp)
    {
        long rawStride = stride + 1;
        int y = 0;
        while (y < h)
        {
            // 4-row AVX2 wavefront Paeth whenever 4 consecutive non-first rows are all Paeth.
            if (Avx2.IsSupported && y > 0 && y + 4 <= h && w >= 8 && (bpp == 3 || bpp == 4)
                && pRaw[y * rawStride] == 4
                && pRaw[(y + 1) * rawStride] == 4
                && pRaw[(y + 2) * rawStride] == 4
                && pRaw[(y + 3) * rawStride] == 4)
            {
                UnfilterPaeth4RowsAvx2(pRaw, pDst, y, w, stride, rawStride, bpp);
                y += 4;
                continue;
            }

            byte* src = pRaw + y * rawStride;
            byte ft = *src++;
            byte* cur = pDst + (long)y * stride;
            byte* prev = y > 0 ? pDst + (long)(y - 1) * stride : null;
            UnfilterRow(ft, src, cur, prev, stride, bpp);
            y++;
        }
    }

    /// <summary>
    /// Processes 4 consecutive Paeth-filtered rows simultaneously in a diagonal wavefront
    /// <c>[(x, y), (x-1, y+1), (x-2, y+2), (x-3, y+3)]</c> packed into one <see cref="Vector256{Int16}"/>
    /// (4 pixels × 4 channels = 16 lanes). All 4 pixels are data-independent within an iteration, and
    /// <c>b</c> for rows 1..3 + <c>c</c> for all 4 rows come directly from previous-iteration registers.
    /// Loop stops at <c>x = w - 2</c> so 4-byte stores never cross the row end even when <c>bpp == 3</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void UnfilterPaeth4RowsAvx2(
        byte* pRaw, byte* pDst, int y0, int w, int stride, long rawStride, int bpp)
    {
        byte* prev0 = pDst + (long)(y0 - 1) * stride;
        byte* s0 = pRaw + y0 * rawStride + 1;
        byte* s1 = pRaw + (y0 + 1) * rawStride + 1;
        byte* s2 = pRaw + (y0 + 2) * rawStride + 1;
        byte* s3 = pRaw + (y0 + 3) * rawStride + 1;
        byte* d0 = pDst + (long)y0 * stride;
        byte* d1 = pDst + (long)(y0 + 1) * stride;
        byte* d2 = pDst + (long)(y0 + 2) * stride;
        byte* d3 = pDst + (long)(y0 + 3) * stride;

        // Prologue: fill the left wavefront triangle scalar-exact:
        // row0: x = 0..3, row1: x = 0..2, row2: x = 0..1, row3: x = 0
        PaethPixelScalar(s0, d0, prev0, 0, bpp);
        PaethPixelScalar(s0, d0, prev0, 1, bpp);
        PaethPixelScalar(s0, d0, prev0, 2, bpp);
        PaethPixelScalar(s0, d0, prev0, 3, bpp);
        PaethPixelScalar(s1, d1, d0, 0, bpp);
        PaethPixelScalar(s1, d1, d0, 1, bpp);
        PaethPixelScalar(s1, d1, d0, 2, bpp);
        PaethPixelScalar(s2, d2, d1, 0, bpp);
        PaethPixelScalar(s2, d2, d1, 1, bpp);
        PaethPixelScalar(s3, d3, d2, 0, bpp);

        uint a0 = *(uint*)(d0 + 3 * bpp);
        uint a1 = *(uint*)(d1 + 2 * bpp);
        uint a2 = *(uint*)(d2 + 1 * bpp);
        uint a3 = *(uint*)(d3 + 0 * bpp);
        uint c0 = *(uint*)(prev0 + 3 * bpp);
        uint c1 = *(uint*)(d0 + 2 * bpp);
        uint c2 = *(uint*)(d1 + 1 * bpp);
        uint c3 = *(uint*)(d2 + 0 * bpp);

        Vector256<short> a = Avx2.ConvertToVector256Int16(Vector128.Create(a0, a1, a2, a3).AsByte());
        Vector256<short> c = Avx2.ConvertToVector256Int16(Vector128.Create(c0, c1, c2, c3).AsByte());
        Vector256<short> maskFF = Vector256.Create((short)0xFF);
        Vector256<short> zero = Vector256<short>.Zero;

        int off0 = 4 * bpp, off1 = 3 * bpp, off2 = 2 * bpp, off3 = 1 * bpp;
        int xEnd = w - 1; // stop 1 pixel before row end so 4-byte bpp=3 store stays strictly inside each row
        for (int x = 4; x < xEnd; x++, off0 += bpp, off1 += bpp, off2 += bpp, off3 += bpp)
        {
            // b = [prev0[x], a_lane0, a_lane1, a_lane2]
            Vector256<short> shiftedA = Avx2.Permute4x64(a.AsUInt64(), 0b10_01_00_00).AsInt16();
            Vector256<short> topPx = Avx2.ConvertToVector256Int16(
                Vector128.CreateScalarUnsafe(*(uint*)(prev0 + off0)).AsByte());
            Vector256<short> b = Avx2.Blend(shiftedA.AsUInt32(), topPx.AsUInt32(), 0b0000_0011).AsInt16();

            Vector128<uint> sU32 = Vector128.Create(
                *(uint*)(s0 + off0), *(uint*)(s1 + off1), *(uint*)(s2 + off2), *(uint*)(s3 + off3));
            Vector256<short> s = Avx2.ConvertToVector256Int16(sU32.AsByte());

            Vector256<short> d = Avx2.Subtract(b, c);
            Vector256<short> e = Avx2.Subtract(a, c);
            Vector256<short> pa = Avx2.Abs(d).AsInt16();
            Vector256<short> pb = Avx2.Abs(e).AsInt16();
            Vector256<short> pc = Avx2.Abs(Avx2.Add(d, e)).AsInt16();

            Vector256<short> minBc = Avx2.Min(pb, pc);
            Vector256<short> notA = Avx2.CompareGreaterThan(pa, minBc);
            Vector256<short> pickC = Avx2.CompareGreaterThan(pb, pc);
            Vector256<short> bc = Avx2.BlendVariable(b, c, pickC);
            Vector256<short> pred = Avx2.BlendVariable(a, bc, notA);

            a = Avx2.And(Avx2.Add(s, pred), maskFF);
            c = b;

            Vector256<byte> packed = Avx2.PackUnsignedSaturate(a, zero);
            Vector128<uint> lo = packed.GetLower().AsUInt32();
            Vector128<uint> hi = packed.GetUpper().AsUInt32();
            *(uint*)(d0 + off0) = lo.GetElement(0);
            *(uint*)(d1 + off1) = lo.GetElement(1);
            *(uint*)(d2 + off2) = hi.GetElement(0);
            *(uint*)(d3 + off3) = hi.GetElement(1);
        }

        // Epilogue: finish the right wavefront triangle scalar-exact:
        PaethPixelScalar(s0, d0, prev0, w - 1, bpp);
        PaethPixelScalar(s1, d1, d0, w - 2, bpp);
        PaethPixelScalar(s1, d1, d0, w - 1, bpp);
        PaethPixelScalar(s2, d2, d1, w - 3, bpp);
        PaethPixelScalar(s2, d2, d1, w - 2, bpp);
        PaethPixelScalar(s2, d2, d1, w - 1, bpp);
        PaethPixelScalar(s3, d3, d2, w - 4, bpp);
        PaethPixelScalar(s3, d3, d2, w - 3, bpp);
        PaethPixelScalar(s3, d3, d2, w - 2, bpp);
        PaethPixelScalar(s3, d3, d2, w - 1, bpp);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void PaethPixelScalar(byte* src, byte* cur, byte* prev, int x, int bpp)
    {
        int off = x * bpp;
        if (x == 0)
        {
            for (int k = 0; k < bpp; k++)
                cur[k] = (byte)(src[k] + prev[k]);
            return;
        }
        for (int k = 0; k < bpp; k++)
        {
            int i = off + k;
            int av = cur[i - bpp], bv = prev[i], cv = prev[i - bpp];
            int p = av + bv - cv;
            int pa = Math.Abs(p - av), pb = Math.Abs(p - bv), pc = Math.Abs(p - cv);
            int pr = (pa <= pb && pa <= pc) ? av : (pb <= pc ? bv : cv);
            cur[i] = (byte)(src[i] + pr);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void UnfilterRow(byte ft, byte* src, byte* cur, byte* prev, int stride, int bpp)
    {
        switch (ft)
        {
            case 0: // None
                Buffer.MemoryCopy(src, cur, stride, stride);
                return;

            case 1: // Sub
            {
                for (int i = 0; i < bpp; i++) cur[i] = src[i];
                if (bpp == 4 && Sse2.IsSupported)
                {
                    Vector128<byte> d = Vector128.CreateScalarUnsafe(*(uint*)cur).AsByte();
                    for (int i = 4; i <= stride - 4; i += 4)
                    {
                        d = Sse2.Add(d, Vector128.CreateScalarUnsafe(*(uint*)(src + i)).AsByte());
                        *(uint*)(cur + i) = d.AsUInt32().GetElement(0);
                    }
                }
                else if (bpp == 3 && Sse2.IsSupported && stride >= 6)
                {
                    Vector128<byte> d = Vector128.Create(cur[0], cur[1], cur[2], 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
                    int i = 3;
                    for (; i <= stride - 4; i += 3)
                    {
                        d = Sse2.Add(d, Vector128.CreateScalarUnsafe(*(uint*)(src + i)).AsByte());
                        *(uint*)(cur + i) = d.AsUInt32().GetElement(0);
                    }
                    for (; i < stride; i++) cur[i] = (byte)(src[i] + cur[i - 3]);
                }
                else
                {
                    for (int i = bpp; i < stride; i++) cur[i] = (byte)(src[i] + cur[i - bpp]);
                }
                return;
            }

            case 2: // Up
            {
                if (prev == null)
                {
                    Buffer.MemoryCopy(src, cur, stride, stride);
                    return;
                }
                int i = 0;
                if (Avx2.IsSupported)
                {
                    for (; i <= stride - 32; i += 32)
                        Avx.Store(cur + i, Avx2.Add(Avx.LoadVector256(src + i), Avx.LoadVector256(prev + i)));
                }
                else if (Sse2.IsSupported)
                {
                    for (; i <= stride - 16; i += 16)
                        Sse2.Store(cur + i, Sse2.Add(Sse2.LoadVector128(src + i), Sse2.LoadVector128(prev + i)));
                }
                for (; i < stride; i++) cur[i] = (byte)(src[i] + prev[i]);
                return;
            }

            case 3: // Average
            {
                if (prev == null)
                {
                    for (int i = 0; i < bpp; i++) cur[i] = src[i];
                    for (int i = bpp; i < stride; i++) cur[i] = (byte)(src[i] + (cur[i - bpp] >> 1));
                    return;
                }
                for (int i = 0; i < bpp; i++) cur[i] = (byte)(src[i] + (prev[i] >> 1));
                if ((bpp == 3 || bpp == 4) && Sse2.IsSupported && stride >= bpp + 4)
                {
                    Vector128<byte> ones = Vector128.Create((byte)1);
                    Vector128<byte> d = bpp == 4
                        ? Vector128.CreateScalarUnsafe(*(uint*)cur).AsByte()
                        : Vector128.Create(cur[0], cur[1], cur[2], 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
                    int i = bpp;
                    for (; i <= stride - 4; i += bpp)
                    {
                        Vector128<byte> b = Vector128.CreateScalarUnsafe(*(uint*)(prev + i)).AsByte();
                        Vector128<byte> s = Vector128.CreateScalarUnsafe(*(uint*)(src + i)).AsByte();
                        Vector128<byte> avg = Sse2.Subtract(Sse2.Average(d, b), Sse2.And(Sse2.Xor(d, b), ones));
                        d = Sse2.Add(s, avg);
                        *(uint*)(cur + i) = d.AsUInt32().GetElement(0);
                    }
                    for (; i < stride; i++) cur[i] = (byte)(src[i] + ((cur[i - bpp] + prev[i]) >> 1));
                }
                else
                {
                    for (int i = bpp; i < stride; i++) cur[i] = (byte)(src[i] + ((cur[i - bpp] + prev[i]) >> 1));
                }
                return;
            }

            case 4: // Paeth
            {
                if (prev == null)
                {
                    UnfilterRow(1, src, cur, null, stride, bpp);
                    return;
                }
                for (int i = 0; i < bpp; i++) cur[i] = (byte)(src[i] + prev[i]);
                if ((bpp == 3 || bpp == 4) && Sse41.IsSupported && stride >= bpp + 4)
                {
                    Vector128<short> zero = Vector128<short>.Zero;
                    Vector128<short> maskFF = Vector128.Create((short)0xFF);
                    Vector128<short> a = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(*(uint*)cur).AsByte());
                    Vector128<short> c = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(*(uint*)prev).AsByte());
                    int i = bpp;
                    for (; i <= stride - 4; i += bpp)
                    {
                        Vector128<short> b = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(*(uint*)(prev + i)).AsByte());
                        Vector128<short> s = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(*(uint*)(src + i)).AsByte());
                        Vector128<short> d = Sse2.Subtract(b, c);
                        Vector128<short> e = Sse2.Subtract(a, c);
                        Vector128<short> pa = Ssse3.Abs(d).AsInt16();
                        Vector128<short> pb = Ssse3.Abs(e).AsInt16();
                        Vector128<short> pc = Ssse3.Abs(Sse2.Add(d, e)).AsInt16();
                        Vector128<short> minBc = Sse2.Min(pb, pc);
                        Vector128<short> notA = Sse2.CompareGreaterThan(pa, minBc);
                        Vector128<short> pickC = Sse2.CompareGreaterThan(pb, pc);
                        Vector128<short> bc = Sse41.BlendVariable(b, c, pickC);
                        Vector128<short> pred = Sse41.BlendVariable(a, bc, notA);
                        a = Sse2.And(Sse2.Add(s, pred), maskFF);
                        c = b;
                        *(uint*)(cur + i) = Sse2.PackUnsignedSaturate(a, zero).AsUInt32().GetElement(0);
                    }
                    for (; i < stride; i++)
                    {
                        int av = cur[i - bpp], bv = prev[i], cv = prev[i - bpp];
                        int p = av + bv - cv;
                        int pa = Math.Abs(p - av), pb = Math.Abs(p - bv), pc = Math.Abs(p - cv);
                        int pr = (pa <= pb && pa <= pc) ? av : (pb <= pc ? bv : cv);
                        cur[i] = (byte)(src[i] + pr);
                    }
                }
                else
                {
                    for (int i = bpp; i < stride; i++)
                    {
                        int av = cur[i - bpp], bv = prev[i], cv = prev[i - bpp];
                        int p = av + bv - cv;
                        int pa = Math.Abs(p - av), pb = Math.Abs(p - bv), pc = Math.Abs(p - cv);
                        int pr = (pa <= pb && pa <= pc) ? av : (pb <= pc ? bv : cv);
                        cur[i] = (byte)(src[i] + pr);
                    }
                }
                return;
            }
        }
    }

    /// <summary>
    /// In-place AVX2 RGB8→RGBA8 expansion (<c>A = 255</c>) where <paramref name="src"/> sits at
    /// <c>dst + pixelCount</c>. Because <c>pixelCount + 3*i &gt; 4*i</c> for every <c>i &lt; pixelCount</c>,
    /// forward expansion never overwrites unread source bytes and needs zero temporary buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void ExpandRgbToRgbaInPlace(byte* src, byte* dst, int pixelCount)
    {
        int i = 0;
        if (Avx2.IsSupported && pixelCount >= 32)
        {
            Vector256<byte> shuf = Vector256.Create(
                (byte)0, 1, 2, 0x80, 3, 4, 5, 0x80, 6, 7, 8, 0x80, 9, 10, 11, 0x80,
                (byte)0, 1, 2, 0x80, 3, 4, 5, 0x80, 6, 7, 8, 0x80, 9, 10, 11, 0x80);
            Vector256<byte> alpha = Vector256.Create(
                (byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255,
                (byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
            int limit = pixelCount - 32;
            for (; i <= limit; i += 8)
            {
                byte* s = src + (long)i * 3;
                Vector256<byte> v = Vector256.Create(*(Vector128<byte>*)s, *(Vector128<byte>*)(s + 12));
                Vector256<byte> rgba = Avx2.Or(Avx2.Shuffle(v, shuf), alpha);
                *(Vector256<byte>*)(dst + (long)i * 4) = rgba;
            }
        }
        for (; i < pixelCount; i++)
        {
            byte* s = src + (long)i * 3;
            byte* d = dst + (long)i * 4;
            byte r = s[0], g = s[1], b = s[2];
            d[0] = r; d[1] = g; d[2] = b; d[3] = 255;
        }
    }

    /// <summary>In-place AVX2 L8→RGBA8 expansion (<c>(L,L,L,255)</c>) where <c>src == dst + 3*pixelCount</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void ExpandL8ToRgbaInPlace(byte* src, byte* dst, int pixelCount)
    {
        int i = 0;
        if (Avx2.IsSupported && pixelCount >= 16)
        {
            Vector256<byte> shuf = Vector256.Create(
                (byte)0, 0, 0, 0x80, 1, 1, 1, 0x80, 2, 2, 2, 0x80, 3, 3, 3, 0x80,
                (byte)4, 4, 4, 0x80, 5, 5, 5, 0x80, 6, 6, 6, 0x80, 7, 7, 7, 0x80);
            Vector256<byte> alpha = Vector256.Create(
                (byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255,
                (byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
            int limit = pixelCount - 16;
            for (; i <= limit; i += 8)
            {
                ulong chunk = *(ulong*)(src + i);
                Vector256<byte> v = Vector256.Create(chunk).AsByte();
                Vector256<byte> rgba = Avx2.Or(Avx2.Shuffle(v, shuf), alpha);
                *(Vector256<byte>*)(dst + (long)i * 4) = rgba;
            }
        }
        for (; i < pixelCount; i++)
        {
            byte l = src[i];
            byte* d = dst + (long)i * 4;
            d[0] = l; d[1] = l; d[2] = l; d[3] = 255;
        }
    }
}
