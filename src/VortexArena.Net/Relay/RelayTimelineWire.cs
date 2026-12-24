using System;
using System.Collections.Generic;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Relay;

/// <summary>
/// [T80] One relay viewer's DVR timeline as the relay sees it (planning/specs/demo-replay-and-spectator.md §18.5): what
/// the viewer's replay control bar needs to draw and scrub a timeline that lives on the relay, not in the client.
/// Times are seconds on the stream's timeline (0 = the stream's first frame), the same seconds <c>demo_seek</c> and
/// <c>demo_time</c> use on the relay, so a value read here can be typed back as a command.
/// </summary>
/// <param name="Playhead">The instant this viewer watches.</param>
/// <param name="LiveEdge">The shared live (delayed) instant: the end of every viewer's timeline.</param>
/// <param name="BufferStart">The oldest instant the relay still holds (the furthest back a seek can land).</param>
/// <param name="Speed">This viewer's rate (1 at the live edge; negative = rewinding).</param>
/// <param name="Paused">Presentation is held, either by the live clock or by the viewer.</param>
/// <param name="Detached">This viewer is off the live edge (on a DVR playback of their own).</param>
/// <param name="DelaySeconds">The delay in effect between the match and the live edge.</param>
/// <param name="TickSeconds">Seconds per recorded tick (the unit of <c>demo_step</c>).</param>
/// <param name="MarkerDigest">Digest of the marker list the relay would send now (<see cref="RelayTimelineWire.MarkerDigest"/>),
/// so a client can tell its list is stale without the list riding every state.</param>
public readonly record struct RelayTimelineState(double Playhead, double LiveEdge, double BufferStart, float Speed,
    bool Paused, bool Detached, float DelaySeconds, float TickSeconds, uint MarkerDigest)
{
    /// <summary>How far behind the live edge the viewer is (0 when live).</summary>
    public double BehindLive => Math.Max(0.0, LiveEdge - Playhead);

    /// <summary>This viewer is at the end of a finalized stream, not waiting for the feed to advance.</summary>
    public bool Terminal { get; init; }

    /// <summary>Particles and animation freeze on pause and rewind.</summary>
    public float PresentationScale => Paused ? 0f : Math.Max(0f, Speed);
}

/// <summary>One marker tick on a relay viewer's timeline: when, and whether a person set it (a bookmark) or the
/// recorder did (a kill, a flag event, a round edge).</summary>
public readonly record struct RelayTimelineMark(double Seconds, DemoMarkerSource Source, DemoMarkerKind Kind);

/// <summary>[match events] One match event on a relay viewer's timeline: when (timeline seconds) and what, with the
/// recorded player ids (the client moves them into the replay's id space).</summary>
public readonly record struct RelayTimelineEvent(double Seconds, DemoMatchEvent Event);

/// <summary>
/// [T80] The relay-to-viewer timeline message (<c>NetControl.RelayTimeline</c>): the state of the viewer's own DVR
/// timeline, and the marker ticks the delay has reached. It exists so a remote viewer's replay control bar can show and
/// scrub a timeline it does not host (spec §18.5 "viewer UI"); every action the bar takes is still one of the
/// per-viewer <c>demo_*</c> client commands, so the message grants nothing the console did not already allow.
///
/// <para><b>Who gets it.</b> Only a relay host sends it, and only to a client that asked for it in its handshake
/// (<see cref="HandshakeWire.ClientFeatures.RelayTimeline"/>); the accept then says so (bit 1 of the replay flag byte).
/// A non-relay server never sends it, and an older client never asks, so neither side sees a byte it does not know
/// (an unknown control byte would be dropped harmlessly anyway). No protocol bump: a bump changes
/// <c>NetProtocol.BuildParity</c> and orphans every recorded demo, for a message no demo carries.</para>
///
/// <para><b>Layout</b> (little-endian, after the control byte): <c>u8 kind</c>, then by kind:
/// <list type="bullet">
///   <item><see cref="KindState"/>: <c>u16 sequence, u8 flags, u32 playhead ms, u32 live edge ms, u32 buffer start ms,
///   f32 speed, f32 delay, f32 tick seconds, u32 marker digest</c>.</item>
///   <item><see cref="KindPresentation"/>: <c>u16 sequence, f32 presentation scale[, u8 flags]</c> on a rate change
///   with the control bar disabled. Shares the state sequence, so an older state cannot undo a pause.</item>
///   <item><see cref="KindMarkers"/>: <c>u32 digest, u16 count (≤ <see cref="MaxMarkers"/>)</c>, then per marker
///   <c>u32 ms, u8 source, u8 kind</c>.</item>
///   <item><see cref="KindEvents"/> ([match events]): <c>u32 epoch, u32 first number, u16 count (≤
///   <see cref="MaxEventsPerMessage"/>)</c>, then per event <c>u32 ms</c> and the <see cref="DemoMatchEvent"/> payload
///   (<c>u8 kind, u16 actor, u16 other, u8 actor team, u8 other team, u8 object, u8 object team, string detail</c>).
///   Incremental, unlike the marker list: each viewer is sent only the events it has not had, numbered so a
///   repeated or overlapping message changes nothing; a new epoch means a new stream and starts the list over.</item>
/// </list>
/// Times travel as whole milliseconds (a u32 covers 49 days; <see cref="MaxTimelineSeconds"/> caps it below that), which
/// is finer than any pixel of a scrub bar and cannot carry a NaN. A reader ignores bytes past the fields it knows, so a
/// later field can be appended without a new kind.</para>
///
/// <para><b>Hostile input.</b> Decoding never throws and refuses (returns false/null) a truncated body, an unknown kind,
/// a non-finite or out-of-range float, a buffer start past the live edge, or more markers than
/// <see cref="MaxMarkers"/>. A refused packet changes nothing on the client.</para>
/// </summary>
public static class RelayTimelineWire
{
    /// <summary>The control byte. <c>NetControl.RelayTimeline</c> (game/net/NetProtocol.cs) is defined AS this
    /// constant, so the two cannot drift apart. 43, not 42: 42 is <c>NetControl.ReplayFollow</c> (T78 recorder gaps),
    /// which landed beside this message.</summary>
    public const byte Control = 43;

    /// <summary>The viewer's timeline state.</summary>
    public const byte KindState = 1;

    /// <summary>The marker ticks.</summary>
    public const byte KindMarkers = 2;

    /// <summary>[match events] The incremental match-event list.</summary>
    public const byte KindEvents = 3;

    public const byte KindPresentation = 4;

    internal static byte[] EncodePresentation(ushort sequence, float scale, bool terminal)
    {
        var w = new BitWriter(terminal ? 9 : 8);
        w.WriteByte(Control);
        w.WriteByte(KindPresentation);
        w.WriteUShort(sequence);
        w.WriteFloat(scale);
        if (terminal)
            w.WriteByte((byte)StateFlags.Terminal);
        return w.ToArray();
    }

    internal static bool TryDecodePresentation(ReadOnlySpan<byte> packet, out ushort sequence, out float scale, out bool terminal)
    {
        sequence = 0;
        scale = 0;
        terminal = false;
        if (PeekKind(packet) != KindPresentation)
            return false;
        var r = new BitReader(packet[2..]);
        sequence = (ushort)r.ReadUShort();
        scale = r.ReadFloat();
        terminal = r.Remaining > 0 && ((StateFlags)r.ReadByte() & StateFlags.Terminal) != 0;
        return !r.BadRead && float.IsFinite(scale) && scale >= 0f && scale <= MaxSpeed;
    }

    /// <summary>[match events] Most events one message carries (a backlog goes out over several broadcasts). Bounds the
    /// packet near 4 KB and what a hostile relay can make a client allocate per message.</summary>
    public const int MaxEventsPerMessage = 64;

    /// <summary>Most marker ticks one message carries: the newest ones win. A ten-minute DVR window of a busy match
    /// holds far fewer kills than this; the cap only bounds what a hostile relay can make a client allocate.</summary>
    public const int MaxMarkers = 256;

    /// <summary>Longest timeline the wire carries (30 days of stream), below the u32-millisecond limit.</summary>
    public const double MaxTimelineSeconds = 30.0 * 24 * 3600;

    /// <summary>Largest speed magnitude accepted (the DVR clamps far lower; this only refuses garbage).</summary>
    public const float MaxSpeed = 64f;

    /// <summary>Encoded size of a state message, control byte included.</summary>
    public const int StateBytes = 1 + 1 + 2 + 1 + 4 * 3 + 4 * 3 + 4;

    [Flags]
    private enum StateFlags : byte
    {
        None = 0,
        Paused = 1,
        Detached = 2,
        Terminal = 4,
    }

    /// <summary>Encode one viewer's state. Times are clamped into the wire's range, never refused: the relay is the
    /// trusted side, and a clamped bar is better than none.</summary>
    public static byte[] EncodeState(ushort sequence, in RelayTimelineState s)
    {
        var w = new BitWriter(StateBytes);
        w.WriteByte(Control);
        w.WriteByte(KindState);
        w.WriteUShort(sequence);
        StateFlags flags = (s.Paused ? StateFlags.Paused : 0) | (s.Detached ? StateFlags.Detached : 0)
            | (s.Terminal ? StateFlags.Terminal : 0);
        w.WriteByte((byte)flags);
        w.WriteULong(ToMs(s.Playhead));
        w.WriteULong(ToMs(s.LiveEdge));
        w.WriteULong(ToMs(Math.Min(s.BufferStart, s.LiveEdge)));
        w.WriteFloat(float.IsFinite(s.Speed) ? Math.Clamp(s.Speed, -MaxSpeed, MaxSpeed) : 1f);
        w.WriteFloat(float.IsFinite(s.DelaySeconds) ? Math.Clamp(s.DelaySeconds, 0f, (float)RelayProtocol.MaxDelaySeconds) : 0f);
        w.WriteFloat(float.IsFinite(s.TickSeconds) && s.TickSeconds > 0f ? Math.Min(s.TickSeconds, 1f) : 1f / 72f);
        w.WriteULong(s.MarkerDigest);
        return w.ToArray();
    }

    /// <summary>Encode the marker ticks, keeping the newest <see cref="MaxMarkers"/> when there are more.
    /// <paramref name="digest"/> is the value <see cref="MarkerDigest"/> gave for the same list.</summary>
    public static byte[] EncodeMarkers(uint digest, IReadOnlyList<RelayTimelineMark> marks)
    {
        ArgumentNullException.ThrowIfNull(marks);
        int skip = Math.Max(0, marks.Count - MaxMarkers);
        int count = marks.Count - skip;
        var w = new BitWriter(8 + count * 6);
        w.WriteByte(Control);
        w.WriteByte(KindMarkers);
        w.WriteULong(digest);
        w.WriteUShort(count);
        for (int i = skip; i < marks.Count; i++)
        {
            w.WriteULong(ToMs(marks[i].Seconds));
            w.WriteByte((byte)marks[i].Source);
            w.WriteByte((byte)marks[i].Kind);
        }
        return w.ToArray();
    }

    /// <summary>[match events] Encode a run of consecutive events numbered from <paramref name="firstSeq"/>, at most
    /// <see cref="MaxEventsPerMessage"/> (the rest are the caller's next message).</summary>
    public static byte[] EncodeEvents(uint epoch, uint firstSeq, IReadOnlyList<RelayTimelineEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        int count = Math.Min(events.Count, MaxEventsPerMessage);
        var w = new BitWriter(12 + count * 24);
        w.WriteByte(Control);
        w.WriteByte(KindEvents);
        w.WriteULong(epoch);
        w.WriteULong(firstSeq);
        w.WriteUShort(count);
        for (int i = 0; i < count; i++)
        {
            w.WriteULong(ToMs(events[i].Seconds));
            events[i].Event.Encode(w);
        }
        return w.ToArray();
    }

    /// <summary>[match events] Decode an event packet into <paramref name="into"/> (cleared first). False on anything
    /// malformed, a count over <see cref="MaxEventsPerMessage"/> (checked before anything is read), or a time past
    /// <see cref="MaxTimelineSeconds"/>; <paramref name="into"/> is then empty.</summary>
    public static bool TryDecodeEvents(ReadOnlySpan<byte> packet, out uint epoch, out uint firstSeq,
        List<RelayTimelineEvent> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        epoch = 0;
        firstSeq = 0;
        if (PeekKind(packet) != KindEvents)
            return false;
        var r = new BitReader(packet);
        r.ReadByte();
        r.ReadByte();
        epoch = r.ReadULong();
        firstSeq = r.ReadULong();
        int count = r.ReadUShort();
        const int MinEventBytes = 4 + 9 + 2; // ms + fixed fields + an empty detail's length
        if (r.BadRead || count > MaxEventsPerMessage || r.Remaining < count * MinEventBytes)
            return false;
        for (int i = 0; i < count; i++)
        {
            uint ms = r.ReadULong();
            int start = r.Position;
            if (r.BadRead || ms / 1000.0 > MaxTimelineSeconds)
            {
                into.Clear();
                return false;
            }
            // The event payload has no length of its own: decode it from the rest, then step over what it used.
            ReadOnlySpan<byte> rest = packet[start..];
            var probe = new BitReader(rest);
            probe.ReadBytes(9);
            int detailLength = probe.ReadUShort();
            int used = 9 + 2 + detailLength;
            if (probe.BadRead || used > rest.Length
                || !DemoMatchEvent.TryDecode(rest[..used], 0, out DemoMatchEvent e))
            {
                into.Clear();
                return false;
            }
            r.ReadBytes(used);
            into.Add(new RelayTimelineEvent(ms / 1000.0, e));
        }
        if (r.BadRead)
        {
            into.Clear();
            return false;
        }
        return true;
    }

    /// <summary>The kind byte of a whole packet (control byte first), or 0 when it is not this message.</summary>
    public static byte PeekKind(ReadOnlySpan<byte> packet)
        => packet.Length >= 2 && packet[0] == Control ? packet[1] : (byte)0;

    /// <summary>Decode a whole state packet (control byte first). False on anything malformed.</summary>
    public static bool TryDecodeState(ReadOnlySpan<byte> packet, out ushort sequence, out RelayTimelineState state)
    {
        sequence = 0;
        state = default;
        if (PeekKind(packet) != KindState)
            return false;
        var r = new BitReader(packet);
        r.ReadByte();
        r.ReadByte();
        sequence = (ushort)r.ReadUShort();
        int flags = r.ReadByte();
        uint playMs = r.ReadULong();
        uint liveMs = r.ReadULong();
        uint startMs = r.ReadULong();
        float speed = r.ReadFloat();
        float delay = r.ReadFloat();
        float tick = r.ReadFloat();
        uint digest = r.ReadULong();
        if (r.BadRead)
            return false;
        double play = playMs / 1000.0, live = liveMs / 1000.0, start = startMs / 1000.0;
        if (live > MaxTimelineSeconds || play > MaxTimelineSeconds || start > live)
            return false;
        if (!float.IsFinite(speed) || Math.Abs(speed) > MaxSpeed || speed == 0f)
            return false;
        if (!float.IsFinite(delay) || delay < 0f || delay > RelayProtocol.MaxDelaySeconds)
            return false;
        if (!float.IsFinite(tick) || tick <= 0f || tick > 1f)
            return false;
        // A playhead outside the buffer is a relay bug or a lie; clamp rather than refuse, the bounds are what the
        // bar must respect.
        play = Math.Clamp(play, start, live);
        var f = (StateFlags)flags;
        state = new RelayTimelineState(play, live, start, speed, (f & StateFlags.Paused) != 0,
            (f & StateFlags.Detached) != 0, delay, tick, digest) { Terminal = (f & StateFlags.Terminal) != 0 };
        return true;
    }

    /// <summary>Decode a whole marker packet. Null on anything malformed, including a count over
    /// <see cref="MaxMarkers"/> (checked before anything is allocated).</summary>
    public static IReadOnlyList<RelayTimelineMark>? TryDecodeMarkers(ReadOnlySpan<byte> packet, out uint digest)
    {
        digest = 0;
        if (PeekKind(packet) != KindMarkers)
            return null;
        var r = new BitReader(packet);
        r.ReadByte();
        r.ReadByte();
        digest = r.ReadULong();
        int count = r.ReadUShort();
        if (r.BadRead || count > MaxMarkers || r.Remaining < count * 6)
            return null;
        var list = new RelayTimelineMark[count];
        for (int i = 0; i < count; i++)
        {
            uint ms = r.ReadULong();
            int source = r.ReadByte();
            int kind = r.ReadByte();
            if (ms / 1000.0 > MaxTimelineSeconds)
                return null;
            DemoMarkerSource src = source == (int)DemoMarkerSource.User ? DemoMarkerSource.User : DemoMarkerSource.Auto;
            // An unknown kind (a newer relay) draws as the plainest tick of its source rather than failing the list.
            DemoMarkerKind k = Enum.IsDefined(typeof(DemoMarkerKind), (byte)kind) ? (DemoMarkerKind)kind
                : src == DemoMarkerSource.User ? DemoMarkerKind.UserBookmark : DemoMarkerKind.Kill;
            list[i] = new RelayTimelineMark(ms / 1000.0, src, k);
        }
        return r.BadRead ? null : list;
    }

    /// <summary>FNV-1a over the marks as they would be encoded (whole milliseconds, source, kind), so a list that
    /// would encode the same bytes has the same digest.</summary>
    public static uint MarkerDigest(IReadOnlyList<RelayTimelineMark> marks)
    {
        ArgumentNullException.ThrowIfNull(marks);
        uint h = 2166136261u;
        h = Mix(h, (uint)marks.Count);
        foreach (RelayTimelineMark m in marks)
        {
            h = Mix(h, ToMs(m.Seconds));
            h = Mix(h, (uint)m.Source | ((uint)m.Kind << 8));
        }
        return h;
    }

    /// <summary>True when <paramref name="incoming"/> is newer than <paramref name="last"/> in u16 serial-number
    /// arithmetic (RFC 1982): the state rides both channels, so an older one can arrive after a newer one.</summary>
    public static bool IsNewer(ushort incoming, ushort last)
    {
        int diff = (ushort)(incoming - last);
        return diff != 0 && diff < 0x8000;
    }

    private static uint ToMs(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
            return 0;
        return (uint)Math.Round(Math.Min(seconds, MaxTimelineSeconds) * 1000.0);
    }

    private static uint Mix(uint h, uint value)
    {
        for (int i = 0; i < 4; i++)
        {
            h ^= value & 0xFF;
            h *= 16777619u;
            value >>= 8;
        }
        return h;
    }
}
