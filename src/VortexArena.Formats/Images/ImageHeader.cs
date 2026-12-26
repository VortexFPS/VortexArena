// Shared DarkPlaces image header readers, originally in LegacyPictureCatalog.
using System.Buffers.Binary;

namespace VortexArena.Formats.Images;

public static class ImageHeader
{
    /// <summary>
    /// The pixel dimensions an image file declares: PNG, JPEG, DDS, TGA or PCX, recognised by
    /// content as image.c does (the extension only chooses which file is opened). False for anything
    /// else, for a truncated header, and for dimensions outside 1..32768.
    /// </summary>
    public static bool TryReadImageSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        width = height = 0;
        bool ok = Png(data, ref width, ref height) || Jpeg(data, ref width, ref height) || Dds(data, ref width, ref height)
            || Pcx(data, ref width, ref height) || Tga(data, ref width, ref height);
        if (ok && width is >= 1 and <= 32768 && height is >= 1 and <= 32768) return true;
        width = height = 0;
        return false;
    }

    // Signature, then the IHDR chunk, which the format requires to be first: width and height big-endian.
    private static bool Png(ReadOnlySpan<byte> d, ref int width, ref int height)
    {
        if (d.Length < 24 || !d[..8].SequenceEqual(stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) || !d.Slice(12, 4).SequenceEqual("IHDR"u8))
            return false;
        uint w = BinaryPrimitives.ReadUInt32BigEndian(d[16..]), h = BinaryPrimitives.ReadUInt32BigEndian(d[20..]);
        if (w > 32768 || h > 32768) return false;
        width = (int)w;
        height = (int)h;
        return true;
    }

    // A chain of segments, each "FF marker length"; the dimensions are in the first start-of-frame
    // marker (C0-CF, except C4 the Huffman tables, C8 an extension and CC arithmetic conditioning).
    private static bool Jpeg(ReadOnlySpan<byte> d, ref int width, ref int height)
    {
        if (d.Length < 4 || d[0] != 0xFF || d[1] != 0xD8) return false;
        int at = 2;
        while (at + 4 <= d.Length)
        {
            if (d[at] != 0xFF) return false;
            byte marker = d[at + 1];
            if (marker == 0xFF) { at++; continue; }             // fill byte
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { at += 2; continue; } // no length
            if (marker is 0xD9 or 0xDA) return false;           // end of image / start of scan: no frame header came
            int length = BinaryPrimitives.ReadUInt16BigEndian(d[(at + 2)..]);
            if (length < 2) return false;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (at + 9 > d.Length) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(d[(at + 5)..]);
                width = BinaryPrimitives.ReadUInt16BigEndian(d[(at + 7)..]);
                return true;
            }
            at += 2 + length;
        }
        return false;
    }

    // "DDS " then a 124-byte header: height at 12, width at 16.
    private static bool Dds(ReadOnlySpan<byte> d, ref int width, ref int height)
    {
        if (d.Length < 20 || !d[..4].SequenceEqual("DDS "u8) || BinaryPrimitives.ReadUInt32LittleEndian(d[4..]) != 124) return false;
        uint h = BinaryPrimitives.ReadUInt32LittleEndian(d[12..]), w = BinaryPrimitives.ReadUInt32LittleEndian(d[16..]);
        if (w > 32768 || h > 32768) return false;
        width = (int)w;
        height = (int)h;
        return true;
    }

    // LoadPCX_BGRA: manufacturer 0x0a, version 5, encoding 1, 8 bits, 1 plane; the size is max - min + 1.
    private static bool Pcx(ReadOnlySpan<byte> d, ref int width, ref int height)
    {
        if (d.Length < 128 || d[0] != 0x0A || d[1] != 5 || d[2] != 1 || d[3] != 8) return false;
        width = BinaryPrimitives.ReadUInt16LittleEndian(d[8..]) - BinaryPrimitives.ReadUInt16LittleEndian(d[4..]) + 1;
        height = BinaryPrimitives.ReadUInt16LittleEndian(d[10..]) - BinaryPrimitives.ReadUInt16LittleEndian(d[6..]) + 1;
        return true;
    }

    // TGA has no signature, so it is tried last and held to what LoadTGA_BGRA accepts: an image type
    // of 1, 2, 3, 9, 10 or 11, a colour map type of 0 or 1, and a pixel size that goes with the type.
    private static bool Tga(ReadOnlySpan<byte> d, ref int width, ref int height)
    {
        if (d.Length < 18) return false;
        int colorMapType = d[1], imageType = d[2], pixelSize = d[16];
        if (colorMapType > 1) return false;
        bool ok = (imageType & ~8) switch
        {
            1 => colorMapType == 1 && pixelSize == 8,     // colour mapped
            2 => pixelSize is 24 or 32,                    // true colour
            3 => pixelSize == 8,                           // greyscale
            _ => false,
        };
        if (!ok) return false;
        width = BinaryPrimitives.ReadUInt16LittleEndian(d[12..]);
        height = BinaryPrimitives.ReadUInt16LittleEndian(d[14..]);
        return true;
    }
}
