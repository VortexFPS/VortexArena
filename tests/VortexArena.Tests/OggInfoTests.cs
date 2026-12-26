using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using VortexArena.Formats.Sound;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The music list reads titles and lengths out of Ogg Vorbis files without decoding them.</summary>
public class OggInfoTests
{
    [Fact]
    public void ReadsTagsAndLength()
    {
        byte[] file = File(Page(0, Identification(48000)), Page(0, Comments("title=Rising Tide", "ARTIST=A Band")), Page(48000 * 90, new byte[] { 0 }));
        Assert.Equal(new OggInfo("Rising Tide", "A Band", 90.0), OggInfo.Read(file));
    }

    [Fact]
    public void ReadsTagsSplitOverTwoPages()
    {
        byte[] tags = Comments("COMMENT=" + new string('x', 600), "TITLE=Long Way Down");
        byte[] file = File(Page(0, Identification(44100)), Page(-1, tags[..510], open: true), Page(0, tags[510..]), Page(44100, new byte[] { 0 }));
        OggInfo info = OggInfo.Read(file);
        Assert.Equal("Long Way Down", info.Title);
        Assert.Equal(1.0, info.Seconds);
    }

    [Fact]
    public void SkipsLastPageWithoutAPosition()
    {
        byte[] file = File(Page(0, Identification(1000)), Page(0, Comments()), Page(5000, new byte[] { 0 }), Page(-1, new byte[] { 0 }));
        Assert.Equal(new OggInfo("", "", 5.0), OggInfo.Read(file));
    }

    [Fact]
    public void DamagedFilesGiveWhatCouldBeRead()
    {
        byte[] file = File(Page(0, Identification(48000)), Page(0, Comments("TITLE=T", "ARTIST=A")), Page(48000, new byte[] { 0 }));
        for (int n = 0; n <= file.Length; n++)
            OggInfo.Read(file.AsSpan(0, n));                    // must not throw at any cut
        Assert.Equal(default, OggInfo.Read("RIFF....WAVEfmt "u8) with { Title = null!, Artist = null! });

        byte[] tags = Comments("TITLE=T");
        BinaryPrimitives.WriteUInt32LittleEndian(tags.AsSpan(7), uint.MaxValue);   // a length far past the end
        Assert.Equal("", OggInfo.Read(File(Page(0, Identification(48000)), Page(0, tags))).Title);
    }

    private static byte[] File(params byte[][] pages) => pages.SelectMany(p => p).ToArray();

    private static byte[] Identification(uint rate)
    {
        byte[] p = new byte[30];
        p[0] = 1;
        "vorbis"u8.CopyTo(p.AsSpan(1));
        p[11] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12), rate);
        return p;
    }

    private static byte[] Comments(params string[] tags)
    {
        var m = new MemoryStream();
        using var w = new BinaryWriter(m);
        w.Write((byte)3);
        w.Write("vorbis"u8);
        foreach (string s in new[] { "encoder" }) { w.Write(s.Length); w.Write(Encoding.UTF8.GetBytes(s)); }
        w.Write(tags.Length);
        foreach (string s in tags) { byte[] b = Encoding.UTF8.GetBytes(s); w.Write(b.Length); w.Write(b); }
        w.Write((byte)1);
        return m.ToArray();
    }

    /// <summary>One page holding one packet; <paramref name="open"/> leaves the packet unfinished (a multiple of 255 bytes).</summary>
    private static byte[] Page(long position, byte[] packet, bool open = false)
    {
        var lacing = new List<byte>();
        int left = packet.Length;
        for (; left >= 255; left -= 255) lacing.Add(255);
        if (!open) lacing.Add((byte)left);
        byte[] head = new byte[27];
        "OggS"u8.CopyTo(head);
        BinaryPrimitives.WriteInt64LittleEndian(head.AsSpan(6), position);
        head[26] = (byte)lacing.Count;
        return head.Concat(lacing).Concat(packet).ToArray();
    }
}
