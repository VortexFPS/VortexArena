using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using VortexArena.Formats.Images;
using Xunit;

namespace VortexArena.Tests;

public class FastPngDecoderTests
{
    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(7, 5, 2)]
    [InlineData(16, 12, 2)]
    [InlineData(17, 13, 6)]
    [InlineData(64, 32, 6)]
    [InlineData(65, 19, 2)]
    [InlineData(33, 21, 0)]
    [InlineData(24, 15, 4)]
    public void TryDecode_MatchesScalarReferenceAcrossAllFilters(int w, int h, byte colorType)
    {
        int bpp = colorType switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => throw new ArgumentOutOfRangeException() };
        int stride = w * bpp;
        var expected = new byte[h * stride];
        var rng = new Random(w * 997 + h * 31 + colorType);
        rng.NextBytes(expected);

        // Mix all 5 filter types AND consecutive Paeth runs (to exercise 4-row AVX2 wavefront + scalar fallback).
        var raw = new byte[h * (stride + 1)];
        for (int y = 0; y < h; y++)
        {
            byte ft = (y >= 3 && y < h - 2) ? (byte)4 : (byte)(y % 5);
            if (y == 0 && ft is 2 or 3 or 4) ft = 1;
            int rawRow = y * (stride + 1);
            raw[rawRow] = ft;
            for (int x = 0; x < stride; x++)
            {
                byte cur = expected[y * stride + x];
                byte a = x >= bpp ? expected[y * stride + x - bpp] : (byte)0;
                byte b = y > 0 ? expected[(y - 1) * stride + x] : (byte)0;
                byte c = (x >= bpp && y > 0) ? expected[(y - 1) * stride + x - bpp] : (byte)0;
                byte pred = ft switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (byte)((a + b) >> 1),
                    4 => Paeth(a, b, c),
                    _ => 0,
                };
                raw[rawRow + 1 + x] = (byte)(cur - pred);
            }
        }

        byte[] png = EncodeMinimalPng(w, h, colorType, raw, splitIdatBytes: 37);
        Assert.True(FastPngDecoder.TryDecode(png, png.Length, n => new byte[n], out int dw, out int dh, out int ch, out byte[]? pixels));
        Assert.Equal(w, dw);
        Assert.Equal(h, dh);
        Assert.Equal(bpp, ch);
        Assert.NotNull(pixels);
        Assert.Equal(expected, pixels);
    }

    [Fact]
    public void TryDecode_RejectsTrnsAndInterlacedCleanly()
    {
        byte[] raw = { 0, 10, 20, 30 };
        byte[] trnsPng = EncodeMinimalPng(1, 1, 2, raw, includeTrns: true);
        Assert.False(FastPngDecoder.TryDecode(trnsPng, trnsPng.Length, n => new byte[n], out _, out _, out _, out _));

        byte[] interPng = EncodeMinimalPng(1, 1, 2, raw, interlace: 1);
        Assert.False(FastPngDecoder.TryDecode(interPng, interPng.Length, n => new byte[n], out _, out _, out _, out _));
    }

    [Theory]
    [InlineData(CompressionLevel.NoCompression, 1)]
    [InlineData(CompressionLevel.Fastest, 1)]
    [InlineData(CompressionLevel.Optimal, 1)]
    [InlineData(CompressionLevel.Optimal, 3)]
    [InlineData(CompressionLevel.Optimal, 4)]
    [InlineData(CompressionLevel.Optimal, 7)]
    [InlineData(CompressionLevel.Optimal, 37)]
    public void FastInflate_MatchesDeflateStreamAcrossBlockTypesAndDistances(CompressionLevel level, int period)
    {
        var input = new byte[16384];
        var rng = new Random(period * 101 + (int)level);
        // Mix repeated periodic patterns (dist=1,3,4,7,37) and random sections to hit stored/fixed/dynamic blocks.
        for (int i = 0; i < input.Length; i++)
            input[i] = i < 8192 ? (byte)((i % period) * 29 + 7) : (byte)rng.Next(256);

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var ds = new DeflateStream(ms, level, leaveOpen: true))
                ds.Write(input, 0, input.Length);
            compressed = ms.ToArray();
        }

        // Exact-size destination buffer (no extra padding!) verifies zero out-of-bounds word writes.
        var output = new byte[input.Length];
        int written = FastInflate.TryDecompress(compressed, 0, compressed.Length, output, output.Length);
        Assert.Equal(input.Length, written);
        Assert.Equal(input, output);
    }

    [Fact]
    public void FastInflate_RejectsTruncatedOrInvalidStreamCleanly()
    {
        byte[] garbage = { 0xFF, 0xFF, 0xFF, 0xFF };
        var dst = new byte[64];
        Assert.Equal(-1, FastInflate.TryDecompress(garbage, 0, garbage.Length, dst, dst.Length));
        Assert.Equal(-1, FastInflate.TryDecompress(Array.Empty<byte>(), 0, 0, dst, dst.Length));
    }

    private static byte Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return (byte)((pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c));
    }

    private static byte[] EncodeMinimalPng(int w, int h, byte colorType, byte[] raw,
        int splitIdatBytes = 0, bool includeTrns = false, byte interlace = 0)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), h);
        ihdr[8] = 8;
        ihdr[9] = colorType;
        ihdr[12] = interlace;
        WriteChunk(ms, "IHDR", ihdr);

        if (includeTrns)
            WriteChunk(ms, "tRNS", new byte[6]);

        byte[] zdata;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
                zs.Write(raw, 0, raw.Length);
            zdata = zms.ToArray();
        }

        if (splitIdatBytes > 0)
        {
            for (int off = 0; off < zdata.Length; off += splitIdatBytes)
            {
                int n = Math.Min(splitIdatBytes, zdata.Length - off);
                WriteChunk(ms, "IDAT", zdata.AsSpan(off, n));
            }
        }
        else
        {
            WriteChunk(ms, "IDAT", zdata);
        }

        WriteChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> hdr = stackalloc byte[8];
        BinaryPrimitives.WriteInt32BigEndian(hdr[..4], data.Length);
        hdr[4] = (byte)type[0]; hdr[5] = (byte)type[1]; hdr[6] = (byte)type[2]; hdr[7] = (byte)type[3];
        s.Write(hdr);
        s.Write(data);
        Span<byte> crc = stackalloc byte[4]; // CRC not checked by FastPngDecoder
        s.Write(crc);
    }

    [Theory]
    [InlineData(64, 64, 4, true)]
    [InlineData(64, 64, 4, false)]
    [InlineData(32, 16, 4, true)]
    [InlineData(16, 64, 4, false)]
    [InlineData(64, 64, 3, true)]
    [InlineData(32, 16, 3, true)]
    [InlineData(64, 64, 1, true)]
    [InlineData(32, 16, 2, true)]
    [InlineData(32, 16, 2, false)]
    public void FastMipmapGen_MatchesScalarReferenceBitForBit(int w, int h, int ch, bool forceOpaqueAlpha)
    {
        Assert.True(FastMipmapGen.CanGenerate(w, h, ch));
        int total = FastMipmapGen.ComputeMipChainBytes(w, h, ch);
        var buf = new byte[total];
        var expected = new byte[total];

        var rng = new Random(w * 31 + h * 7 + ch * 13 + (forceOpaqueAlpha ? 1 : 0));
        int mip0Len = w * h * ch;
        rng.NextBytes(buf.AsSpan(0, mip0Len));
        if (ch == 4 || ch == 2)
        {
            for (int i = ch - 1; i < mip0Len; i += ch)
                buf[i] = 255;
            if (!forceOpaqueAlpha)
                buf[mip0Len - 1] = 128; // single non-opaque alpha pixel at the very end
        }
        Array.Copy(buf, expected, mip0Len);

        // Compute scalar reference chain.
        int srcOff = 0, sw = w, sh = h;
        while (sw > 1 || sh > 1)
        {
            int dw = Math.Max(1, sw >> 1);
            int dh = Math.Max(1, sh >> 1);
            int dstOff = srcOff + sw * sh * ch;
            for (int y = 0; y < dh; y++)
            for (int x = 0; x < dw; x++)
            {
                int d = dstOff + (y * dw + x) * ch;
                if (sw >= 2 && sh >= 2)
                {
                    int s00 = srcOff + ((y * 2) * sw + x * 2) * ch;
                    int s01 = s00 + ch;
                    int s10 = s00 + sw * ch;
                    int s11 = s10 + ch;
                    for (int c = 0; c < ch; c++)
                        expected[d + c] = (byte)((expected[s00 + c] + expected[s01 + c] + expected[s10 + c] + expected[s11 + c] + 2) >> 2);
                }
                else if (sw >= 2)
                {
                    int s0 = srcOff + (x * 2) * ch;
                    for (int c = 0; c < ch; c++)
                        expected[d + c] = (byte)((expected[s0 + c] + expected[s0 + ch + c] + 1) >> 1);
                }
                else
                {
                    int s0 = srcOff + (y * 2) * ch;
                    for (int c = 0; c < ch; c++)
                        expected[d + c] = (byte)((expected[s0 + c] + expected[s0 + ch + c] + 1) >> 1);
                }
            }
            srcOff = dstOff;
            sw = dw;
            sh = dh;
        }

        FastMipmapGen.GenerateInPlace(buf, w, h, ch, out bool allOpaque);

        Assert.Equal(forceOpaqueAlpha || ch is 1 or 3, allOpaque);
        Assert.Equal(expected, buf);
    }

    private static byte[] ToUnfilteredScanlines(byte[] pixels, int w, int h, int ch)
    {
        int stride = w * ch;
        var raw = new byte[h * (stride + 1)];
        for (int y = 0; y < h; y++)
            Array.Copy(pixels, y * stride, raw, y * (stride + 1) + 1, stride);
        return raw;
    }

    [Fact]
    public void TryDecodeWithMipmaps_ProducesMipChainAndAlphaState()
    {
        const int w = 32, h = 32, ch = 4;
        var mip0 = new byte[w * h * ch];
        var rng = new Random(999);
        rng.NextBytes(mip0);
        for (int i = 3; i < mip0.Length; i += 4)
            mip0[i] = 255;

        byte[] png = EncodeMinimalPng(w, h, colorType: 6, ToUnfilteredScanlines(mip0, w, h, ch));
        Assert.True(FastPngDecoder.TryDecodeWithMipmaps(
            png, png.Length, generateMipmaps: true, n => new byte[n],
            out int outW, out int outH, out int outCh, out bool hasMips, out int alphaState, out byte[]? pixels));

        Assert.Equal(w, outW);
        Assert.Equal(h, outH);
        Assert.Equal(ch, outCh);
        Assert.True(hasMips);
        Assert.Equal(1, alphaState);
        Assert.NotNull(pixels);
        Assert.Equal(FastMipmapGen.ComputeMipChainBytes(w, h, ch), pixels!.Length);
        Assert.Equal(mip0, pixels.AsSpan(0, mip0.Length).ToArray());

        // Non-power-of-two PNG must decode cleanly with hasMips=false.
        const int nw = 30, nh = 20;
        var npot = new byte[nw * nh * 3];
        rng.NextBytes(npot);
        byte[] npotPng = EncodeMinimalPng(nw, nh, colorType: 2, ToUnfilteredScanlines(npot, nw, nh, 3));
        Assert.True(FastPngDecoder.TryDecodeWithMipmaps(
            npotPng, npotPng.Length, generateMipmaps: true, n => new byte[n],
            out int nwOut, out int nhOut, out int nCh, out bool nMips, out int nAlpha, out byte[]? nPx));
        Assert.Equal(nw, nwOut);
        Assert.Equal(nh, nhOut);
        Assert.Equal(3, nCh);
        Assert.False(nMips);
        Assert.Equal(1, nAlpha);
        Assert.Equal(npot, nPx);
    }

    [Theory]
    [InlineData(64, 32, 3, 2)] // RGB8 -> RGBA8
    [InlineData(64, 32, 1, 0)] // L8 -> RGBA8
    [InlineData(4, 4, 3, 2)]   // tiny RGB8 scalar tail
    [InlineData(4, 4, 1, 0)]   // tiny L8 scalar tail
    public void TryDecodeWithMipmaps_ExpandOpaqueToRgba8_BitExact(int w, int h, int srcCh, byte colorType)
    {
        var rng = new Random(w * 97 + h * 31 + srcCh);
        var srcMip0 = new byte[w * h * srcCh];
        rng.NextBytes(srcMip0);
        byte[] png = EncodeMinimalPng(w, h, colorType, ToUnfilteredScanlines(srcMip0, w, h, srcCh));

        Assert.True(FastPngDecoder.TryDecodeWithMipmaps(
            png, png.Length, generateMipmaps: true, n => new byte[n],
            out int outW, out int outH, out int outCh, out bool hasMips, out int alphaState, out byte[]? actual,
            expandOpaqueToRgba8: true));

        Assert.Equal(w, outW);
        Assert.Equal(h, outH);
        Assert.Equal(4, outCh);
        Assert.True(hasMips);
        Assert.Equal(1, alphaState);
        Assert.NotNull(actual);

        // Reference: expand manually then run FastMipmapGen on RGBA8.
        int total = FastMipmapGen.ComputeMipChainBytes(w, h, 4);
        var expected = new byte[total];
        for (int i = 0; i < w * h; i++)
        {
            if (srcCh == 3)
            {
                expected[i * 4]     = srcMip0[i * 3];
                expected[i * 4 + 1] = srcMip0[i * 3 + 1];
                expected[i * 4 + 2] = srcMip0[i * 3 + 2];
                expected[i * 4 + 3] = 255;
            }
            else
            {
                byte l = srcMip0[i];
                expected[i * 4] = l; expected[i * 4 + 1] = l; expected[i * 4 + 2] = l; expected[i * 4 + 3] = 255;
            }
        }
        FastMipmapGen.GenerateInPlace(expected, w, h, 4, out bool refOpaque);
        Assert.True(refOpaque);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(180)]
    [InlineData(269)]
    [InlineData(270)]
    [InlineData(271)]
    public void FastInflate_SmallDstCapAroundFastLoopThreshold_NeverOverruns(int dstCap)
    {
        // Build payloads with skewed byte frequencies so DeflateStream emits a dynamic Huffman block
        // (btype=2, complete tree) with srcLen >= 16 while dstCap < 270. Also test truncated dstCap
        // (smaller than payload) with sentinel guard bytes after dstCap to catch any buffer overrun.
        var payload = new byte[dstCap];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)(i % 3 == 0 ? 0x41 : (i % 7 == 0 ? 0x42 : (0x30 + (i % 13))));

        using var ms = new MemoryStream();
        using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            ds.Write(payload, 0, payload.Length);
        byte[] compressed = ms.ToArray();

        const int Guard = 64;
        var dst = new byte[dstCap + Guard];
        Array.Fill(dst, (byte)0xCC);
        int written = FastInflate.TryDecompress(compressed, 0, compressed.Length, dst, dstCap);
        Assert.Equal(dstCap, written);
        Assert.Equal(payload, dst.AsSpan(0, dstCap).ToArray());
        for (int i = dstCap; i < dst.Length; i++)
            Assert.Equal((byte)0xCC, dst[i]);

        // Also test deliberate under-sized dstCap (must return -1 and never touch sentinel guard bytes).
        if (dstCap > 32)
        {
            int smallCap = dstCap - 17;
            Array.Fill(dst, (byte)0xDD);
            int err = FastInflate.TryDecompress(compressed, 0, compressed.Length, dst, smallCap);
            Assert.Equal(-1, err);
            for (int i = smallCap; i < dst.Length; i++)
                Assert.Equal((byte)0xDD, dst[i]);
        }
    }
}
