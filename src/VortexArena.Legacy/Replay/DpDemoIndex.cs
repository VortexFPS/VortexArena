// [T81] Legacy .dem timeline: one cheap pass over a DarkPlaces recording that answers what the playback itself
// cannot know until it gets there - how long the recording is, where each level starts, how long a recorded tick
// is, and a seed that identifies it - so a timeline can show a duration, clamp seeks and step by ticks before a
// single message has been parsed.
using System.Buffers.Binary;
using VortexArena.Legacy.Protocol;

namespace VortexArena.Legacy.Replay;

/// <summary>
/// [T81] What one scan of a <c>.dem</c> file knows (planning/specs/demo-replay-and-spectator.md §19).
///
/// Why a scan and not a parse: the server time of a message is only known for certain by parsing it, and parsing a
/// recording means running its client program (svc_csqcentities payloads are opaque to anything but the csprogs
/// that recorded them). But DarkPlaces writes <c>svc_time</c> FIRST in every unreliable update
/// (SV_WriteClientdataToMessage), so a message whose first byte is svc_time carries its stamp in bytes 1-4 - on
/// the bundled recordings 99.6 % and 50 % of messages do; the rest carry reliable data first. Those stamps are
/// enough for the duration, the level boundaries and the tick length. The playback itself never trusts them for
/// WHICH messages to read: it reads by its own parsed clock, exactly as linear play does
/// (<see cref="LegacyClientSession.FastForwardDemo"/>), and uses the index only to know which level a timeline
/// instant falls in.
///
/// Timeline seconds start at the first stamp of the first level (the first frame a viewer sees) and run on
/// across level changes: a stamp that goes BACKWARDS by more than <see cref="LevelRestartSeconds"/> is a new level
/// (a server's clock restarts with its map), whose timeline offset is where the previous level ended.
/// </summary>
public sealed class DpDemoIndex
{
    /// <summary>A stamp this much earlier than the one before it starts a new level (a map change restarts sv.time;
    /// network reordering cannot happen inside a recording, so any decrease is suspect, but a small one is noise).</summary>
    public const double LevelRestartSeconds = 0.5;

    /// <summary>One level of the recording: its first message and the span of server time it covers.</summary>
    public readonly record struct Segment(int FirstMessage, double StartServerTime, double EndServerTime, double TimelineOffset)
    {
        public double Length => Math.Max(0, EndServerTime - StartServerTime);
    }

    /// <summary>One message that began with svc_time: its index (counting server-to-client messages only, as
    /// <see cref="LegacyClientSession.DemoMessages"/> does) and its stamp on the timeline.</summary>
    public readonly record struct Stamp(int Message, double TimelineSeconds);

    private readonly List<Segment> _segments;
    private readonly List<Stamp> _stamps;

    private DpDemoIndex(List<Segment> segments, List<Stamp> stamps, int messages, int seed, double tick, string? error)
    {
        _segments = segments;
        _stamps = stamps;
        Messages = messages;
        Seed = seed;
        TickSeconds = tick;
        Error = error;
    }

    /// <summary>Server-to-client messages in the file.</summary>
    public int Messages { get; }

    /// <summary>FNV-1a over the whole file: the same recording always gives the same seed, two different ones
    /// almost never do. Every random number the client program draws during playback derives from it.</summary>
    public int Seed { get; }

    /// <summary>The recorded tick (the median gap between consecutive stamps; DarkPlaces' sys_ticrate, 1/30 s
    /// on the bundled recordings). 1/30 s when the recording has fewer than two stamps.</summary>
    public double TickSeconds { get; }

    /// <summary>Why the scan stopped early (a truncated file), or null. Everything before it is indexed.</summary>
    public string? Error { get; }

    /// <summary>The levels, in order. Empty for a recording that never reached a stamped update.</summary>
    public IReadOnlyList<Segment> Segments => _segments;

    /// <summary>Every stamped message, in file order.</summary>
    public IReadOnlyList<Stamp> Stamps => _stamps;

    /// <summary>Seconds from the first stamped frame to the last, across every level.</summary>
    public double Duration => _segments.Count == 0 ? 0 : _segments[^1].TimelineOffset + _segments[^1].Length;

    /// <summary>The level a timeline instant falls in: the last one starting at or before it (0 for none).</summary>
    public int SegmentAt(double timelineSeconds)
    {
        for (int i = _segments.Count - 1; i > 0; i--)
            if (timelineSeconds >= _segments[i].TimelineOffset)
                return i;
        return 0;
    }

    /// <summary>The level that message <paramref name="message"/> (0-based) belongs to.</summary>
    public int SegmentOfMessage(int message)
    {
        for (int i = _segments.Count - 1; i > 0; i--)
            if (message >= _segments[i].FirstMessage)
                return i;
        return 0;
    }

    /// <summary>A timeline instant as the server time of its level (what the session's clock reads there).</summary>
    public double ToServerTime(double timelineSeconds, out int segment)
    {
        segment = SegmentAt(timelineSeconds);
        if (_segments.Count == 0) return timelineSeconds;
        Segment s = _segments[segment];
        return s.StartServerTime + (timelineSeconds - s.TimelineOffset);
    }

    /// <summary>The session clock's reading in level <paramref name="segment"/> as timeline seconds.</summary>
    public double ToTimeline(int segment, double serverTime)
    {
        if (_segments.Count == 0) return serverTime;
        Segment s = _segments[Math.Clamp(segment, 0, _segments.Count - 1)];
        return s.TimelineOffset + (serverTime - s.StartServerTime);
    }

    /// <summary>
    /// The stamp <paramref name="ticks"/> recorded frames away from the one nearest <paramref name="timelineSeconds"/>
    /// (clamped to the first and last), for <c>demo_step</c>: stepping lands on recorded frames whatever sub-frame
    /// phase playback stopped at. Falls back to whole <see cref="TickSeconds"/> when nothing is stamped.
    /// </summary>
    public double StepFrom(double timelineSeconds, int ticks)
    {
        if (_stamps.Count == 0)
            return Math.Clamp((Math.Round(timelineSeconds / TickSeconds) + ticks) * TickSeconds, 0, Duration);
        int lo = 0, hi = _stamps.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_stamps[mid].TimelineSeconds < timelineSeconds) lo = mid + 1;
            else hi = mid;
        }
        // lo: the first stamp at or after the instant; the one before may be nearer.
        if (lo > 0 && timelineSeconds - _stamps[lo - 1].TimelineSeconds <= _stamps[lo].TimelineSeconds - timelineSeconds)
            lo--;
        return _stamps[Math.Clamp(lo + ticks, 0, _stamps.Count - 1)].TimelineSeconds;
    }

    /// <summary>Scan a recording from its current position (the start). The stream is read to its end and not
    /// disposed. Never throws on a damaged file: what was read before the damage is indexed and
    /// <see cref="Error"/> says why it stopped.</summary>
    public static DpDemoIndex Scan(Stream demo)
    {
        ArgumentNullException.ThrowIfNull(demo);
        uint hash = 2166136261;
        HashingStream hashing = new(demo, h => hash = h, hash);
        DpDemoReader reader = new(hashing);
        List<Segment> segments = new();
        List<Stamp> stamps = new();
        List<double> gaps = new();
        int messages = 0;
        double segStart = double.NaN, segLast = double.NaN, offset = 0;
        int segFirst = 0;
        while (reader.TryReadMessage(out DpDemoMessage message))
        {
            int index = messages++;
            byte[] data = message.Data;
            if (data.Length < 5 || data[0] != (byte)Svc.Time) continue;
            double time = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(1, 4));
            if (!double.IsFinite(time)) continue;
            if (double.IsNaN(segStart))
            {
                segStart = segLast = time;
                segFirst = index;
            }
            else if (time < segLast - LevelRestartSeconds)
            {
                // A new level: close the one before where its clock stopped.
                segments.Add(new Segment(segFirst, segStart, segLast, offset));
                offset += segLast - segStart;
                segStart = segLast = time;
                segFirst = index;
            }
            else
            {
                if (time > segLast) gaps.Add(time - segLast);
                segLast = Math.Max(segLast, time);
            }
            stamps.Add(new Stamp(index, offset + (time - segStart)));
        }
        if (!double.IsNaN(segStart)) segments.Add(new Segment(segFirst, segStart, segLast, offset));
        // Drain what DpDemoReader did not read (a clean end reads everything; an error may not), so the seed is the
        // whole file's.
        Span<byte> rest = stackalloc byte[4096];
        while (hashing.Read(rest) > 0) { }
        double tick = 1.0 / 30;
        if (gaps.Count > 0)
        {
            gaps.Sort();
            tick = gaps[gaps.Count / 2];
        }
        return new DpDemoIndex(segments, stamps, messages, unchecked((int)hash), tick, reader.Error);
    }

    /// <summary>Scan a file on disk.</summary>
    public static DpDemoIndex Scan(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return Scan(stream);
    }

    // FNV-1a over every byte read through it: the seed is computed by the one pass the scan makes anyway.
    private sealed class HashingStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action<uint> _publish;
        private uint _hash;

        public HashingStream(Stream inner, Action<uint> publish, uint seed)
        {
            _inner = inner;
            _publish = publish;
            _hash = seed;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = _inner.Read(buffer);
            uint h = _hash;
            for (int i = 0; i < n; i++) h = (h ^ buffer[i]) * 16777619;
            _hash = h;
            _publish(h);
            return n;
        }

        // The reader skips client-to-server blocks with Seek when it can; hashing must see every byte, so this
        // stream is not seekable and the reader reads them instead.
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
