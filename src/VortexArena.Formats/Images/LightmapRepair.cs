using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace VortexArena.Formats.Images;

/// <summary>
/// Corrected luxels for one external lightmap (or deluxe) page of a map pack: <c>maps/&lt;map&gt;/lm_NNNN.lmrepair</c>
/// beside the page's own name, written by <c>tools/data/make-lightmap-repair.py</c>.
///
/// <para>The map packs are compiled in a separate repository, and a compile can bake in light that does not
/// belong. In xoylent.pk3 of release maps-2026.08 the lamps of the rooms shine through the floor and leave rings
/// of bright dots on the underside of the map; Xonotic's compile of the same source has none. The dots are in the
/// lightmap picture, so no light, corona or cvar of the game can take them away - only other luxels can.</para>
///
/// <para>A repair names the SHA-256 of the page FILE it corrects. A page from any other compile (a later release
/// of the pack, or a server's own copy) does not match and is used as it is, so a repair retires itself when the
/// pack is compiled again.</para>
/// </summary>
public sealed class LightmapRepair
{
    /// <summary>The file extension, without the dot.</summary>
    public const string Extension = "lmrepair";

    private const int HeaderSize = 8 + 32 + 16;
    private const int MaxPageSize = 8192;
    private static ReadOnlySpan<byte> Magic => "VALMREP1"u8;

    private readonly byte[] _pageHash;
    private readonly (int Start, int Length)[] _runs;
    private readonly byte[] _rgb;

    public int Width { get; }
    public int Height { get; }
    /// <summary>How many luxels it replaces.</summary>
    public int LuxelCount { get; }

    private LightmapRepair(byte[] pageHash, int width, int height, (int, int)[] runs, byte[] rgb)
    {
        _pageHash = pageHash;
        Width = width;
        Height = height;
        _runs = runs;
        _rgb = rgb;
        LuxelCount = rgb.Length / 3;
    }

    /// <summary>The virtual path of the repair for an image, or null when the image is not a lightmap page
    /// (<c>maps/&lt;map&gt;/lm_NNNN.*</c>).</summary>
    public static string? PathFor(string imagePath)
    {
        int slash = imagePath.LastIndexOf('/');
        int dot = imagePath.LastIndexOf('.');
        if (slash < 0 || dot < slash
            || !imagePath.StartsWith("maps/", StringComparison.OrdinalIgnoreCase)
            || !imagePath.AsSpan(slash + 1).StartsWith("lm_", StringComparison.OrdinalIgnoreCase))
            return null;
        return string.Concat(imagePath.AsSpan(0, dot + 1), Extension);
    }

    /// <summary>Read a repair file. Throws <see cref="AssetParseException"/> for anything malformed.</summary>
    public static LightmapRepair Parse(ReadOnlySpan<byte> file)
    {
        if (file.Length < HeaderSize || !file[..8].SequenceEqual(Magic))
            throw new AssetParseException("not a lightmap repair");
        byte[] hash = file.Slice(8, 32).ToArray();
        int width = BinaryPrimitives.ReadInt32LittleEndian(file[40..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(file[44..]);
        int runCount = BinaryPrimitives.ReadInt32LittleEndian(file[48..]);
        int luxels = BinaryPrimitives.ReadInt32LittleEndian(file[52..]);
        if (width is < 1 or > MaxPageSize || height is < 1 or > MaxPageSize
            || luxels < 0 || luxels > width * height || runCount < 0 || runCount > luxels)
            throw new AssetParseException("lightmap repair: impossible sizes");

        byte[] body = new byte[runCount * 6 + luxels * 3];
        try
        {
            using var deflate = new DeflateStream(new MemoryStream(file[HeaderSize..].ToArray()), CompressionMode.Decompress);
            deflate.ReadExactly(body);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
        {
            throw new AssetParseException("lightmap repair: damaged data", e);
        }

        var runs = new (int, int)[runCount];
        long total = 0;
        for (int i = 0; i < runCount; i++)
        {
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(i * 6));
            int length = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(i * 6 + 4));
            if (start + (long)length > width * height)
                throw new AssetParseException("lightmap repair: a run leaves the page");
            runs[i] = ((int)start, length);
            total += length;
        }
        if (total != luxels)
            throw new AssetParseException("lightmap repair: the runs do not add up");
        return new LightmapRepair(hash, width, height, runs, body[(runCount * 6)..]);
    }

    /// <summary>Whether this repair was made for exactly this page file.</summary>
    public bool Matches(ReadOnlySpan<byte> pageFile)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(pageFile, hash);
        return hash.SequenceEqual(_pageHash);
    }

    /// <summary>
    /// Put the corrected luxels into the decoded page, <paramref name="channels"/> bytes a texel (3 or 4, red
    /// first; a fourth is left as it is). False, and nothing written, when the page is not the repair's size.
    /// </summary>
    public bool Apply(Span<byte> pixels, int width, int height, int channels)
    {
        if (width != Width || height != Height || channels is not (3 or 4) || pixels.Length < width * height * channels)
            return false;
        int from = 0;
        foreach ((int start, int length) in _runs)
            for (int i = 0; i < length; i++, from += 3)
                _rgb.AsSpan(from, 3).CopyTo(pixels[((start + i) * channels)..]);
        return true;
    }
}
