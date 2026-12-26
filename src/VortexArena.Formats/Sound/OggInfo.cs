using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VortexArena.Formats.Sound;

/// <summary>What a music list needs to know about an Ogg Vorbis file: its tags and how long it plays.</summary>
/// <param name="Title">The TITLE tag, empty when the file has none.</param>
/// <param name="Artist">The ARTIST tag, empty when the file has none.</param>
/// <param name="Seconds">Playing time, 0 when it cannot be told.</param>
public readonly record struct OggInfo(string Title, string Artist, double Seconds)
{
    /// <summary>
    /// Reads the two header packets at the start of the file and the sample position on its last page. No sound is
    /// decoded. A file that is not Ogg Vorbis, or is cut short, gives whatever could be read.
    /// </summary>
    public static OggInfo Read(ReadOnlySpan<byte> file)
    {
        string title = "", artist = "";
        uint rate = 0;
        List<byte[]> packets = HeaderPackets(file, 2);
        if (packets.Count > 0 && IsHeader(packets[0], 1) && packets[0].Length >= 16)
            rate = BinaryPrimitives.ReadUInt32LittleEndian(packets[0].AsSpan(12));
        if (packets.Count > 1 && IsHeader(packets[1], 3))
            ReadTags(packets[1].AsSpan(7), ref title, ref artist);

        double seconds = 0.0;
        if (rate > 0 && LastPosition(file) is var last and > 0)
            seconds = (double)last / rate;
        return new OggInfo(title, artist, seconds);
    }

    private static bool IsHeader(byte[] p, byte type) => p.Length >= 7 && p[0] == type && p.AsSpan(1, 6).SequenceEqual("vorbis"u8);

    /// <summary>The first <paramref name="count"/> packets, put back together from the pages they are split over.</summary>
    private static List<byte[]> HeaderPackets(ReadOnlySpan<byte> file, int count)
    {
        var packets = new List<byte[]>();
        var open = new MemoryStream();
        int at = 0;
        while (packets.Count < count && at + 27 <= file.Length && file.Slice(at, 4).SequenceEqual("OggS"u8))
        {
            int segments = file[at + 26], body = at + 27 + segments;
            if (body > file.Length) break;
            for (int i = 0; i < segments && packets.Count < count; i++)
            {
                int size = file[at + 27 + i];
                if (body + size > file.Length) return packets;
                open.Write(file.Slice(body, size));
                body += size;
                if (size == 255) continue;             // the packet goes on in the next segment
                packets.Add(open.ToArray());
                open.SetLength(0);
            }
            at = body;
        }
        return packets;
    }

    private static void ReadTags(ReadOnlySpan<byte> b, ref string title, ref string artist)
    {
        if (!Take(ref b, out _) || b.Length < 4) return;                       // the encoder's name
        uint tags = BinaryPrimitives.ReadUInt32LittleEndian(b);
        b = b[4..];
        for (uint i = 0; i < tags && Take(ref b, out string tag); i++)
        {
            int eq = tag.IndexOf('=');
            if (eq <= 0) continue;
            string value = tag[(eq + 1)..].Trim();
            if (title.Length == 0 && tag.AsSpan(0, eq).Equals("TITLE", StringComparison.OrdinalIgnoreCase)) title = value;
            else if (artist.Length == 0 && tag.AsSpan(0, eq).Equals("ARTIST", StringComparison.OrdinalIgnoreCase)) artist = value;
        }
    }

    private static bool Take(ref ReadOnlySpan<byte> b, out string text)
    {
        text = "";
        if (b.Length < 4) return false;
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(b);
        if (n > b.Length - 4) return false;
        text = Encoding.UTF8.GetString(b.Slice(4, (int)n));
        b = b[(4 + (int)n)..];
        return true;
    }

    /// <summary>The last page's granule position: how many samples have been played by the end of it.</summary>
    private static long LastPosition(ReadOnlySpan<byte> file)
    {
        int end = file.Length;
        while (end > 0)
        {
            int at = file[..end].LastIndexOf("OggS"u8);
            if (at < 0) return 0;
            if (at + 14 <= file.Length && BinaryPrimitives.ReadInt64LittleEndian(file[(at + 6)..]) is var pos and >= 0) return pos;
            end = at;                                  // -1: no packet ends on this page
        }
        return 0;
    }
}
