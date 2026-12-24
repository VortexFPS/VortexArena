using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65] Cuts a frame range out of an AVI 1.0 file (the MJPEG + PCM file Godot's Movie Maker writes) by copying
/// chunks, never re-encoding, and can hash every frame on the way.
///
/// Why this exists: Godot's movie writer can only be switched on at launch, so it records from the first frame the
/// engine draws: the loading curtain, the warm-up and the pre-roll all land in the file before the clip. Trimming
/// here keeps the "AVI always, zero dependencies" promise of video-capture.md §4: without ffmpeg the user still
/// gets exactly the clip. Copying chunks keeps the frames byte-identical to what the engine encoded, so
/// <see cref="FrameHash"/>es of two captures can be compared to prove the capture is deterministic.
///
/// What it understands: a RIFF <c>AVI </c> with an <c>hdrl</c> list (<c>avih</c>, one <c>strl</c> per stream with
/// <c>strh</c>/<c>strf</c>, an optional <c>odml</c>/<c>dmlh</c>), a <c>movi</c> list of <c>NNdb</c>/<c>NNdc</c> video and
/// <c>NNwb</c> audio chunks (an inner <c>rec </c> list is flattened), and an <c>idx1</c>. Audio chunks belong to the
/// video frame they follow (the writer emits each frame's picture, then its sound); audio before the first picture
/// belongs to frame 0. A file whose sizes were never patched (the writer died) is read to its physical end.
/// OpenDML (&gt;1 GB, <c>AVIX</c>) extensions are not handled — see the spec's risks.
/// </summary>
public static class AviClip
{
    private const uint AviIfKeyframe = 0x10;

    /// <summary>The SHA-256 of one frame's picture chunk and of its sound (all its audio chunks, concatenated).</summary>
    public readonly record struct FrameHash(string Video, string Audio);

    public sealed class Result
    {
        public int SourceFrames { get; init; }
        public int FirstFrame { get; init; }
        public int KeptFrames { get; init; }
        public long KeptAudioBytes { get; init; }
        public IReadOnlyList<FrameHash> Hashes { get; init; } = Array.Empty<FrameHash>();
    }

    private sealed class Chunk
    {
        public string Id = "";
        public long DataOffset;     // file offset of the payload
        public uint Size;           // payload size (unpadded)
        public int Frame;           // owning video frame
        public bool IsVideo;
    }

    private sealed class Layout
    {
        public long HdrlOffset = -1, HdrlLength;   // the whole hdrl LIST chunk (header included)
        public readonly List<(long Offset, long Length)> PreMovi = new(); // other top-level chunks before movi, copied verbatim
        public long AvihTotalFramesAt = -1, DmlhTotalFramesAt = -1;
        public readonly List<(string Type, long LengthAt, uint SampleSize, ushort BlockAlign)> Streams = new();
        public readonly List<Chunk> Movi = new();
        public int Frames;
        public CaptureSize Size;
    }

    /// <summary>Count the video frames of an AVI.</summary>
    public static int CountFrames(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Parse(fs).Frames;
    }

    /// <summary>Copy frames [<paramref name="firstFrame"/>, +<paramref name="frameCount"/>) of <paramref name="sourcePath"/> to
    /// <paramref name="destPath"/> (a different file).</summary>
    public static Result Trim(string sourcePath, string destPath, int firstFrame, int frameCount, bool hashes)
    {
        if (Path.GetFullPath(sourcePath) == Path.GetFullPath(destPath))
            throw new ArgumentException("trim in place is not supported", nameof(destPath));
        using FileStream src = File.OpenRead(sourcePath);
        using FileStream dst = File.Create(destPath);
        return Trim(src, dst, firstFrame, frameCount, hashes);
    }

    // The runner needs the same index to calibrate the clip and to trim it. Check the movie dimensions
    // before opening the destination; Godot can write a perfectly valid movie at an unintended size.
    internal static Result TrimCapture(string sourcePath, string destPath, CaptureRenderResult result,
        CaptureSize expected, bool hashes, out long offset)
    {
        using FileStream src = File.OpenRead(sourcePath);
        Layout layout = Parse(src);
        if (!expected.IsWindowSize && layout.Size != expected)
            throw new InvalidDataException($"requested {expected}, but Movie Maker wrote an AVI of {layout.Size.Width}x{layout.Size.Height}");
        if (!CaptureTrim.Locate(layout.Frames, result, out int first, out offset, out string? error))
            throw new InvalidDataException(error);
        using var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        return Trim(src, dst, layout, first, result.WindowFrames, hashes);
    }

    public static Result Trim(Stream src, Stream dst, int firstFrame, int frameCount, bool hashes)
        => Trim(src, dst, Parse(src), firstFrame, frameCount, hashes);

    private static Result Trim(Stream src, Stream dst, Layout layout, int firstFrame, int frameCount, bool hashes)
    {
        if (layout.Frames == 0)
            throw new InvalidDataException("the AVI holds no video frames");
        if (firstFrame < 0 || frameCount < 1 || firstFrame + frameCount > layout.Frames)
            throw new ArgumentOutOfRangeException(nameof(firstFrame),
                $"frames {firstFrame}..{firstFrame + frameCount - 1} are outside the file's 0..{layout.Frames - 1}");
        int last = firstFrame + frameCount - 1;

        var kept = layout.Movi.Where(c => c.Frame >= firstFrame && c.Frame <= last).ToList();
        long audioBytes = kept.Where(c => !c.IsVideo).Sum(c => (long)c.Size);
        var perStreamBytes = new Dictionary<int, long>();
        foreach (Chunk c in kept)
        {
            int s = StreamIndex(c.Id);
            perStreamBytes[s] = perStreamBytes.GetValueOrDefault(s) + c.Size;
        }

        var w = new BinaryWriter(dst, Encoding.ASCII, leaveOpen: true);
        long riffStart = dst.Position;
        w.Write(Ascii("RIFF"));
        w.Write(0u);
        w.Write(Ascii("AVI "));

        // Header: copied with the frame totals and each stream's length patched.
        if (layout.HdrlOffset >= 0)
        {
            byte[] hdrl = ReadAt(src, layout.HdrlOffset, layout.HdrlLength);
            void Patch(long at, uint value)
            {
                if (at >= 0)
                    BinaryPrimitives.WriteUInt32LittleEndian(hdrl.AsSpan((int)(at - layout.HdrlOffset)), value);
            }
            Patch(layout.AvihTotalFramesAt, (uint)frameCount);
            Patch(layout.DmlhTotalFramesAt, (uint)frameCount);
            for (int s = 0; s < layout.Streams.Count; s++)
            {
                var (type, lengthAt, sampleSize, blockAlign) = layout.Streams[s];
                if (type == "vids")
                    Patch(lengthAt, (uint)frameCount);
                else if (type == "auds")
                {
                    long bytes = perStreamBytes.GetValueOrDefault(s);
                    uint unit = sampleSize > 0 ? sampleSize : blockAlign > 0 ? blockAlign : 1u;
                    Patch(lengthAt, (uint)(bytes / unit));
                }
            }
            w.Write(hdrl);
        }
        foreach (var (offset, length) in layout.PreMovi)
            w.Write(ReadAt(src, offset, length));

        // movi: the kept chunks in their original order.
        long moviHeader = dst.Position;
        w.Write(Ascii("LIST"));
        w.Write(0u);
        long moviFourcc = dst.Position;
        w.Write(Ascii("movi"));
        var index = new List<(string Id, uint Offset, uint Size)>(kept.Count);
        var hashList = new List<FrameHash>(hashes ? frameCount : 0);
        using var audioHash = hashes ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        string? pendingVideo = null;
        byte[] buffer = new byte[81920];
        foreach (Chunk c in kept)
        {
            if (hashes && c.IsVideo)
            {
                if (pendingVideo is not null)
                    hashList.Add(new FrameHash(pendingVideo, Convert.ToHexString(audioHash!.GetHashAndReset())));
                pendingVideo = null;
            }
            index.Add((c.Id, (uint)(dst.Position - moviFourcc), c.Size));
            w.Write(Ascii(c.Id));
            w.Write(c.Size);
            using var videoHash = hashes && c.IsVideo ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
            src.Position = c.DataOffset;
            long left = c.Size;
            while (left > 0)
            {
                int n = src.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                if (n <= 0)
                    throw new EndOfStreamException($"chunk {c.Id} at {c.DataOffset} is truncated");
                w.Write(buffer, 0, n);
                if (videoHash is not null)
                    videoHash.AppendData(buffer, 0, n);
                else if (hashes)
                    audioHash!.AppendData(buffer, 0, n);
                left -= n;
            }
            if ((c.Size & 1) != 0)
                w.Write((byte)0);
            if (videoHash is not null)
                pendingVideo = Convert.ToHexString(videoHash.GetHashAndReset());
        }
        if (hashes && pendingVideo is not null)
            hashList.Add(new FrameHash(pendingVideo, Convert.ToHexString(audioHash!.GetHashAndReset())));
        long moviEnd = dst.Position;
        PatchSize(dst, moviHeader + 4, moviEnd - moviHeader - 8);

        w.Write(Ascii("idx1"));
        w.Write((uint)(index.Count * 16));
        foreach (var (id, offset, size) in index)
        {
            w.Write(Ascii(id));
            w.Write(AviIfKeyframe);
            w.Write(offset);
            w.Write(size);
        }
        long end = dst.Position;
        PatchSize(dst, riffStart + 4, end - riffStart - 8);
        dst.Position = end;
        w.Flush();

        return new Result
        {
            SourceFrames = layout.Frames,
            FirstFrame = firstFrame,
            KeptFrames = frameCount,
            KeptAudioBytes = audioBytes,
            Hashes = hashList,
        };
    }

    /// <summary>One line per frame: <c>index video-sha256 audio-sha256</c>, the <c>--capture-hashes</c> file.</summary>
    public static string FormatHashes(IReadOnlyList<FrameHash> hashes)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < hashes.Count; i++)
            sb.Append(i).Append(' ').Append(hashes[i].Video).Append(' ').Append(hashes[i].Audio).Append('\n');
        return sb.ToString();
    }

    private static Layout Parse(Stream s)
    {
        var layout = new Layout();
        Span<byte> h = stackalloc byte[12];
        s.Position = 0;
        if (s.Read(h) != 12 || Fourcc(h[..4]) != "RIFF" || Fourcc(h[8..12]) != "AVI ")
            throw new InvalidDataException("not a RIFF AVI file");
        long riffEnd = Math.Min(s.Length, 8 + (long)BinaryPrimitives.ReadUInt32LittleEndian(h[4..8]));
        if (riffEnd <= 12)
            riffEnd = s.Length; // sizes never patched: the writer did not finish
        long pos = 12;
        bool sawMovi = false;
        Span<byte> ch = stackalloc byte[12];
        while (pos + 8 <= s.Length)
        {
            s.Position = pos;
            int got = s.Read(ch);
            if (got < 8)
                break;
            string id = Fourcc(ch[..4]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(ch[4..8]);
            string listType = got >= 12 && id == "LIST" ? Fourcc(ch[8..12]) : "";
            long dataStart = pos + 8;
            long dataEnd = dataStart + size;
            if (id == "LIST" && listType == "movi")
            {
                if (size == 0 || dataEnd > s.Length)
                    dataEnd = s.Length; // unfinished file
                ReadMovi(s, dataStart + 4, dataEnd, layout);
                sawMovi = true;
            }
            else if (!sawMovi && id == "LIST" && listType == "hdrl")
            {
                layout.HdrlOffset = pos;
                layout.HdrlLength = 8 + size + (size & 1);
                ReadHdrl(s, dataStart + 4, Math.Min(dataEnd, s.Length), layout);
            }
            else if (!sawMovi && id != "idx1")
            {
                layout.PreMovi.Add((pos, Math.Min(8 + size + (size & 1), s.Length - pos)));
            }
            if (dataEnd > s.Length)
                break;
            pos = dataEnd + (size & 1);
            if (pos >= riffEnd && sawMovi)
                break;
        }
        return layout;
    }

    private static void ReadHdrl(Stream s, long pos, long end, Layout layout)
    {
        Span<byte> ch = stackalloc byte[12];
        while (pos + 8 <= end)
        {
            s.Position = pos;
            int got = s.Read(ch);
            if (got < 8)
                return;
            string id = Fourcc(ch[..4]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(ch[4..8]);
            long data = pos + 8;
            if (id == "avih")
            {
                if (size < 40 || data + 40 > end)
                    throw new InvalidDataException("truncated AVI main header");
                layout.AvihTotalFramesAt = data + 16;
                s.Position = data + 32; // AVIMAINHEADER.dwWidth, dwHeight
                s.ReadExactly(ch[..8]);
                layout.Size = new CaptureSize(BinaryPrimitives.ReadInt32LittleEndian(ch),
                    BinaryPrimitives.ReadInt32LittleEndian(ch[4..]));
            }
            else if (id == "LIST" && got >= 12 && Fourcc(ch[8..12]) == "strl")
                ReadStrl(s, data + 4, Math.Min(data + size, end), layout);
            else if (id == "LIST" && got >= 12 && Fourcc(ch[8..12]) == "odml")
                ReadOdml(s, data + 4, Math.Min(data + size, end), layout);
            pos = data + size + (size & 1);
        }
    }

    private static void ReadStrl(Stream s, long pos, long end, Layout layout)
    {
        string type = "";
        long lengthAt = -1;
        uint sampleSize = 0;
        ushort blockAlign = 0;
        Span<byte> ch = stackalloc byte[8];
        Span<byte> body = stackalloc byte[48];
        while (pos + 8 <= end)
        {
            s.Position = pos;
            if (s.Read(ch) < 8)
                break;
            string id = Fourcc(ch[..4]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(ch[4..8]);
            long data = pos + 8;
            int want = (int)Math.Min(size, (uint)body.Length);
            int got = s.Read(body[..want]);
            if (id == "strh" && got >= 48)
            {
                type = Fourcc(body[..4]);
                lengthAt = data + 32;
                sampleSize = BinaryPrimitives.ReadUInt32LittleEndian(body[44..48]);
            }
            else if (id == "strf" && type == "auds" && got >= 14)
            {
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(body[12..14]);
            }
            pos = data + size + (size & 1);
        }
        layout.Streams.Add((type, lengthAt, sampleSize, blockAlign));
    }

    private static void ReadOdml(Stream s, long pos, long end, Layout layout)
    {
        Span<byte> ch = stackalloc byte[8];
        while (pos + 8 <= end)
        {
            s.Position = pos;
            if (s.Read(ch) < 8)
                return;
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(ch[4..8]);
            if (Fourcc(ch[..4]) == "dmlh")
                layout.DmlhTotalFramesAt = pos + 8;
            pos = pos + 8 + size + (size & 1);
        }
    }

    private static void ReadMovi(Stream s, long pos, long end, Layout layout)
    {
        Span<byte> ch = stackalloc byte[12];
        int frame = -1;
        int videoStream = layout.Streams.FindIndex(t => t.Type == "vids");
        while (pos + 8 <= end)
        {
            s.Position = pos;
            int got = s.Read(ch);
            if (got < 8)
                break;
            string id = Fourcc(ch[..4]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(ch[4..8]);
            if (id == "LIST" && got >= 12 && Fourcc(ch[8..12]) == "rec ")
            {
                pos += 12; // flatten: walk into the rec list's children
                continue;
            }
            long data = pos + 8;
            if (data + size > end)
                break; // a torn last chunk of an unfinished file
            if (id is not ("JUNK" or "idx1"))
            {
                bool isVideo = videoStream >= 0
                    ? StreamIndex(id) == videoStream && (id.EndsWith("db", StringComparison.Ordinal) || id.EndsWith("dc", StringComparison.Ordinal))
                    : id.EndsWith("db", StringComparison.Ordinal) || id.EndsWith("dc", StringComparison.Ordinal);
                if (isVideo)
                    frame++;
                layout.Movi.Add(new Chunk { Id = id, DataOffset = data, Size = size, Frame = Math.Max(frame, 0), IsVideo = isVideo });
            }
            pos = data + size + (size & 1);
        }
        layout.Frames = frame + 1;
    }

    private static int StreamIndex(string id)
        => id.Length >= 2 && char.IsAsciiDigit(id[0]) && char.IsAsciiDigit(id[1]) ? (id[0] - '0') * 10 + (id[1] - '0') : -1;

    private static string Fourcc(ReadOnlySpan<byte> b) => Encoding.ASCII.GetString(b[..4]);

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] ReadAt(Stream s, long offset, long length)
    {
        var bytes = new byte[length];
        s.Position = offset;
        s.ReadExactly(bytes);
        return bytes;
    }

    private static void PatchSize(Stream s, long at, long value)
    {
        long keep = s.Position;
        s.Position = at;
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)Math.Min(value, uint.MaxValue));
        s.Write(b);
        s.Position = keep;
    }
}
