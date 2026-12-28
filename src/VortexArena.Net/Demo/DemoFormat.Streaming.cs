using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace VortexArena.Net.Demo;

/// <summary>
/// [T80] The demo container split into its two halves (planning/specs/demo-replay-and-spectator.md §18.4): the
/// FRAME codec (header + frame records, append-only, works on any stream) and the FILE logic (keyframe index, final
/// roster, section trailer, header patch) that needs a seekable stream and lives in <see cref="Writer"/> /
/// <see cref="Reader"/>. The relay uplink, the relay's own recorder and any pipe (stdout, a socket) use only the first
/// half, so a stream and a file are the same bytes up to the point where a file is finished.
///
/// <para>A stream written by <see cref="StreamWriter"/> is also a valid crash-truncated <c>.xgd</c>: its patch fields
/// are 0, so <see cref="Reader"/> rebuilds the index by scanning, exactly as it does for a recording cut by a crash.</para>
/// </summary>
public static partial class DemoFormat
{
    /// <summary>Bytes in a frame record's head: byte type, uint tick, float serverTime, int payloadLength.</summary>
    public const int FrameHeadBytes = 13;

    /// <summary>The largest frame payload a streaming reader accepts (16 MiB). A 72 Hz keyframe of a full server is
    /// tens of kilobytes; anything near this is corrupt or hostile, and a reader of an untrusted stream must not
    /// allocate whatever length the stream claims.</summary>
    public const int MaxFramePayloadBytes = 16 * 1024 * 1024;

    /// <summary>The header's fixed part in bytes (magic … startWallclock), before the ushort blob length.</summary>
    public const int HeaderFixedBytes = 42;

    /// <summary>Write the header the way every container starts: the fixed part (with the given patch values; a
    /// stream writes zeros) then the variable blob behind its ushort length.</summary>
    public static void WriteHeaderTo(BinaryWriter w, DemoHeaderInfo h, uint frameCount, float durationSeconds, long indexOffset)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(h);
        w.Write(Magic);
        w.Write(FormatVersion);
        w.Write(h.BuildParity);
        w.Write(h.TickRate);
        w.Write(h.KeyframeIntervalSeconds);
        w.Write(frameCount);
        w.Write(durationSeconds);
        w.Write(indexOffset);
        w.Write(h.StartWallclockUnixMs);

        // variable-length tail behind a ushort byte-length so a reader can skip straight to the frames.
        using var blobMs = new MemoryStream();
        using (var blob = new BinaryWriter(blobMs, Encoding.UTF8, leaveOpen: true))
        {
            WriteString(blob, h.MapName);
            WriteString(blob, h.Gametype);
            blob.Write((byte)Math.Min(h.Roster.Count, byte.MaxValue));
            for (int i = 0; i < h.Roster.Count && i < byte.MaxValue; i++)
                WriteRosterEntry(blob, h.Roster[i]);
            // v3 tail ([T78]): who recorded it, and the map's content hash (spec §15 items 4 and 6).
            blob.Write((byte)h.Kind);
            blob.Write(h.RecorderNetId);
            WriteString(blob, h.MapHash);
        }
        w.Write((ushort)blobMs.Length);
        w.Write(blobMs.GetBuffer(), 0, (int)blobMs.Length);
    }

    /// <summary>
    /// Read a header into <paramref name="into"/> and return its index offset (0 for a stream or a crash-truncated
    /// file). Reads exactly the header's bytes, never seeks, so it works on a pipe. Throws
    /// <see cref="InvalidDataException"/> for a non-demo or an unreadable version, <see cref="EndOfStreamException"/>
    /// for a cut header.
    /// </summary>
    public static long ReadHeaderFrom(BinaryReader r, DemoHeaderInfo into)
    {
        ArgumentNullException.ThrowIfNull(r);
        ArgumentNullException.ThrowIfNull(into);
        if (r.ReadUInt32() != Magic)
            throw new InvalidDataException("not an XGDM demo file");
        ushort version = r.ReadUInt16();
        if (version < MinReadableVersion || version > FormatVersion)
            throw new InvalidDataException(version > FormatVersion
                ? $"demo format version {version} needs a newer build (this build reads {MinReadableVersion}-{FormatVersion})"
                : $"unsupported demo format version {version} (this build reads {MinReadableVersion}-{FormatVersion})");
        into.FormatVersion = version;
        into.BuildParity = r.ReadUInt32();
        into.TickRate = r.ReadSingle();
        into.KeyframeIntervalSeconds = r.ReadSingle();
        into.FrameCount = r.ReadUInt32();
        into.DurationSeconds = r.ReadSingle();
        long indexOffset = r.ReadInt64();
        into.StartWallclockUnixMs = r.ReadInt64();

        int blobLength = r.ReadUInt16();
        byte[] blob = r.ReadBytes(blobLength);
        if (blob.Length != blobLength)
            throw new EndOfStreamException("demo header cut short");
        using var br = new BinaryReader(new MemoryStream(blob, writable: false), Encoding.UTF8);
        into.MapName = ReadString(br);
        into.Gametype = ReadString(br);
        into.Roster.Clear();
        int rosterCount = br.ReadByte();
        for (int i = 0; i < rosterCount; i++)
            into.Roster.Add(ReadRosterEntry(br));
        if (version >= 3 && br.BaseStream.Position < blob.Length)
        {
            // [T78] v3 tail. A v2 file simply has none (Kind Server, no recorder, unknown map hash).
            into.Kind = (DemoKind)br.ReadByte();
            into.RecorderNetId = br.ReadInt32();
            into.MapHash = ReadString(br);
        }
        // anything past what this build knows is a future-minor header tail: skipped with the blob.
        return indexOffset;
    }

    /// <summary>[T80] The header as bytes (what the relay uplink's StreamHeader message carries).</summary>
    public static byte[] EncodeHeader(DemoHeaderInfo h)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            WriteHeaderTo(w, h, 0, 0f, 0);
        return ms.ToArray();
    }

    /// <summary>[T80 F2] A deep copy of a header (through its own encoding, so it can never miss a field). A recorder
    /// grows its header's roster in place; the relay hands the same received header to a buffer and a recorder, and
    /// each must own its copy.</summary>
    public static DemoHeaderInfo CloneHeader(DemoHeaderInfo h)
    {
        if (!TryDecodeHeader(EncodeHeader(h), out DemoHeaderInfo? copy))
            throw new InvalidOperationException("header does not round-trip");
        return copy!;
    }

    /// <summary>[T80] Decode <see cref="EncodeHeader"/>'s bytes. False (never an exception) for anything malformed,
    /// cut short, or followed by trailing bytes: the bytes come off the network.</summary>
    public static bool TryDecodeHeader(ReadOnlySpan<byte> bytes, out DemoHeaderInfo? header)
    {
        header = null;
        try
        {
            using var ms = new MemoryStream(bytes.ToArray(), writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            var h = new DemoHeaderInfo();
            ReadHeaderFrom(r, h);
            if (ms.Position != ms.Length)
                return false;
            if (!float.IsFinite(h.TickRate) || h.TickRate <= 0f || h.TickRate > 1000f
                || !float.IsFinite(h.KeyframeIntervalSeconds))
                return false;
            header = h;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException
                                       or ArgumentException or DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Write one frame record (head + payload). The only place a frame's bytes are laid out.</summary>
    public static void WriteFrameRecord(BinaryWriter w, DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
    {
        w.Write((byte)type);
        w.Write(tick);
        w.Write(serverTime);
        w.Write(payload.Length);
        w.Write(payload);
    }

    // =====================================================================================
    //  Streaming writer / reader (no seeking, no index, no trailer)
    // =====================================================================================

    /// <summary>
    /// [T80] Append-only demo writer for a NON-seekable stream: the header (patch fields 0), then frame records as
    /// they come. No index and no trailer; a reader treats the result like a crash-truncated recording and scans.
    /// Keyframe positions are counted here (a pipe has no Position) and exposed for callers that index elsewhere.
    /// </summary>
    public sealed class StreamWriter : IDisposable
    {
        private readonly BinaryWriter _out;
        private readonly bool _leaveOpen;
        private readonly Stream _stream;
        private long _written;

        public StreamWriter(Stream stream, DemoHeaderInfo header, bool leaveOpen = false)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            if (!stream.CanWrite)
                throw new ArgumentException("demo stream writer needs a writable stream", nameof(stream));
            _leaveOpen = leaveOpen;
            _out = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            byte[] head = EncodeHeader(header);
            _out.Write(head);
            _written = head.Length;
        }

        /// <summary>Bytes written so far (header included): the offset the next frame starts at.</summary>
        public long BytesWritten => _written;

        /// <summary>Frames written so far.</summary>
        public uint FrameCount { get; private set; }

        public void WriteFrame(DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
        {
            WriteFrameRecord(_out, type, tick, serverTime, payload);
            _written += FrameHeadBytes + payload.Length;
            FrameCount++;
        }

        public void Flush() => _out.Flush();

        public void Dispose()
        {
            _out.Flush();
            _out.Dispose();
            if (!_leaveOpen)
                _stream.Dispose();
        }
    }

    /// <summary>
    /// [T80] Sequential demo reader for ANY stream (a pipe, a socket, a file read front to back): the header, then one
    /// frame at a time. Never seeks, never reads the index. A cut or hostile stream ends the read cleanly
    /// (<see cref="TryReadFrame"/> false, <see cref="Truncated"/> set) instead of throwing or allocating what a bogus
    /// length claims.
    /// </summary>
    public sealed class StreamReader : IDisposable
    {
        private readonly BinaryReader _in;
        private readonly Stream _stream;
        private readonly bool _leaveOpen;

        public DemoHeaderInfo Header { get; } = new();

        /// <summary>The stream ended inside a frame, or a frame claimed an impossible length.</summary>
        public bool Truncated { get; private set; }

        public StreamReader(Stream stream, bool leaveOpen = false)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            _leaveOpen = leaveOpen;
            _in = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            ReadHeaderFrom(_in, Header);
        }

        /// <summary>Read the next frame. False at a clean end of stream, or (with <see cref="Truncated"/>) at a cut
        /// or malformed record. Reads exactly the record's bytes.</summary>
        public bool TryReadFrame(out DemoFrame frame)
        {
            frame = default;
            if (Truncated)
                return false;
            Span<byte> head = stackalloc byte[FrameHeadBytes];
            int got = ReadFully(head);
            if (got == 0)
                return false; // clean end between records
            if (got < FrameHeadBytes)
                return Cut();
            int length = BinaryPrimitives.ReadInt32LittleEndian(head[9..]);
            if (length < 0 || length > MaxFramePayloadBytes)
                return Cut();
            byte[] payload = length == 0 ? Array.Empty<byte>() : new byte[length];
            if (ReadFully(payload) < length)
                return Cut();
            frame.Type = (DemoFrameType)head[0];
            frame.Tick = BinaryPrimitives.ReadUInt32LittleEndian(head[1..]);
            frame.ServerTime = BinaryPrimitives.ReadSingleLittleEndian(head[5..]);
            frame.Payload = payload;
            return true;
        }

        private bool Cut()
        {
            Truncated = true;
            return false;
        }

        private int ReadFully(Span<byte> into)
        {
            int total = 0;
            while (total < into.Length)
            {
                int n = _stream.Read(into[total..]);
                if (n <= 0)
                    break;
                total += n;
            }
            return total;
        }

        public void Dispose()
        {
            _in.Dispose();
            if (!_leaveOpen)
                _stream.Dispose();
        }
    }
}

/// <summary>
/// [T80] Where <see cref="DemoPlayback"/> reads recorded frames from: a finished or crash-truncated file
/// (<see cref="DemoFormat.Reader"/>), or the relay's live ring buffer (<c>RelayFrameBuffer</c>). Offsets are opaque
/// positions the source hands out and takes back; a reader must not do arithmetic on them.
///
/// <para>A live source grows at its end (<see cref="LastServerTime"/> moves) and may forget its beginning
/// (<see cref="EarliestServerTime"/> moves, <see cref="FirstFrameOffset"/> follows). The timeline origin,
/// <see cref="FirstServerTime"/>, never moves, so playhead seconds stay comparable across every playback opened on
/// the same source.</para>
/// </summary>
public interface IDemoFrameSource : IDisposable
{
    DemoHeaderInfo Header { get; }

    /// <summary>Offset of the earliest frame still readable.</summary>
    long FirstFrameOffset { get; }

    /// <summary>The timeline origin: the server time of the stream's first frame ever. Never moves.</summary>
    float FirstServerTime { get; }

    /// <summary>Server time of the newest readable frame.</summary>
    float LastServerTime { get; }

    /// <summary>The oldest instant a seek can still reach (a keyframe's time). A file: <see cref="FirstServerTime"/>.</summary>
    float EarliestServerTime { get; }

    /// <summary><see cref="LastServerTime"/> − <see cref="FirstServerTime"/>.</summary>
    float DurationSeconds { get; }

    IReadOnlyList<DemoMarker> Markers { get; }
    DemoLoopIndex? LoopIndex { get; }
    DemoAssetManifest? Assets { get; }

    bool TryPeekFrameHead(long offset, out DemoFrameType type, out uint tick, out float serverTime, out long nextOffset);
    bool ReadFrameAt(ref long offset, out DemoFrame frame);
    bool TryFindKeyframeAtOrBefore(float serverTime, out DemoFormat.KeyframeIndexEntry entry);
}
