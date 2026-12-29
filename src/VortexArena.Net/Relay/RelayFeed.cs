using System;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Relay;

/// <summary>
/// [T80 F2] Codecs for the uplink FEED (spec §18.3): the messages that carry the match itself, server → relay, plus
/// the relay's ack. Same rules as <c>RelayMessages.cs</c>: every Write emits the id byte, every TryRead expects the
/// reader just past it and refuses anything malformed (truncated, trailing bytes, an unknown frame type, a
/// non-finite time, an oversized payload). The relay faces the internet; a refusal drops the link.
///
/// <para>A <see cref="RelayMessageId.Frame"/> body is a demo frame record minus its length field (the datagram has
/// one): <c>byte type, uint tick, float serverTime, payload…</c>. The payload is exactly what a <c>.xgd</c> stores,
/// written by the shared <see cref="DemoFrameEncoder"/>, so the relay can buffer, play and record it without
/// re-encoding.</para>
/// </summary>
public static class RelayFeed
{
    /// <summary>Bytes in a Frame message before its payload (id, type, tick, time).</summary>
    public const int FrameOverheadBytes = 1 + 1 + 4 + 4;

    // A State with just channel zero ends a keyframe's sticky set. Older readers ignore that
    // channel; new relays consume the fence without putting it in the buffer or the recording.
    internal const byte KeyframeEnd = 0;

    internal static void WriteKeyframeEnd(BitWriter w, ReadOnlySpan<byte> keyframe)
    {
        var stamp = new BitReader(keyframe[2..]); // after the message id and frame type
        WriteFrame(w, DemoFrameType.State, stamp.ReadULong(), stamp.ReadFloat(), [KeyframeEnd]);
    }

    public static void WriteFrame(BitWriter w, DemoFrameType type, uint tick, float serverTime, ReadOnlySpan<byte> payload)
    {
        w.WriteByte((byte)RelayMessageId.Frame);
        w.WriteByte((byte)type);
        w.WriteULong(tick);
        w.WriteFloat(serverTime);
        w.WriteBytes(payload);
    }

    /// <summary>Read a Frame body. The payload is copied out (the datagram buffer is the transport's).</summary>
    public static bool TryReadFrame(ref BitReader r, out DemoFrameType type, out uint tick, out float serverTime, out byte[] payload)
    {
        type = (DemoFrameType)r.ReadByte();
        tick = r.ReadULong();
        serverTime = r.ReadFloat();
        payload = Array.Empty<byte>();
        if (r.BadRead || !IsKnownFrameType(type) || !float.IsFinite(serverTime) || serverTime < 0f)
            return false;
        int length = r.Remaining;
        if (length > DemoFormat.MaxFramePayloadBytes)
            return false;
        payload = length == 0 ? Array.Empty<byte>() : r.ReadBytes(length).ToArray();
        return !r.BadRead && r.Remaining == 0;
    }

    /// <summary>The frame types a match server's encoder writes. <c>Input</c> is a client-recording slot and never
    /// rides the uplink. (A relay refuses a feed with any other type, which is safe only because a relay and its match
    /// server always run the same build: the handshake refuses a different build parity.)</summary>
    public static bool IsKnownFrameType(DemoFrameType type) => type is DemoFrameType.Keyframe or DemoFrameType.Snapshot
        or DemoFrameType.Event or DemoFrameType.State or DemoFrameType.ViewAngles or DemoFrameType.MatchEvent;

    public static void WriteStreamHeader(BitWriter w, DemoHeaderInfo header)
    {
        w.WriteByte((byte)RelayMessageId.StreamHeader);
        w.WriteBytes(DemoFormat.EncodeHeader(header));
    }

    public static bool TryReadStreamHeader(ref BitReader r, out DemoHeaderInfo? header)
    {
        header = null;
        int length = r.Remaining;
        if (length <= 0 || length > MaxHeaderBytes)
            return false;
        ReadOnlySpan<byte> bytes = r.ReadBytes(length);
        return !r.BadRead && DemoFormat.TryDecodeHeader(bytes, out header);
    }

    /// <summary>A header is a few strings and at most 255 roster entries; 64 KiB is the blob's own ushort limit.</summary>
    public const int MaxHeaderBytes = DemoFormat.HeaderFixedBytes + 2 + ushort.MaxValue;

    public static void WriteMarker(BitWriter w, in DemoMarker m)
    {
        w.WriteByte((byte)RelayMessageId.Marker);
        w.WriteULong(m.Id);
        w.WriteULong(m.Tick);
        w.WriteByte((byte)m.Source);
        w.WriteByte((byte)m.Kind);
        RelayCodec.WriteBounded(w, m.Label, RelayProtocol.MaxNameBytes);
        w.WriteLong(m.AuthorNetId);
        w.WriteFloat(m.PreSeconds);
        w.WriteFloat(m.PostSeconds);
    }

    public static bool TryReadMarker(ref BitReader r, out DemoMarker marker)
    {
        marker = default;
        uint id = r.ReadULong();
        uint tick = r.ReadULong();
        var source = (DemoMarkerSource)r.ReadByte();
        var kind = (DemoMarkerKind)r.ReadByte();
        if (!RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxNameBytes, out string label))
            return false;
        int author = r.ReadLong();
        float pre = r.ReadFloat();
        float post = r.ReadFloat();
        if (r.BadRead || r.Remaining != 0 || !float.IsFinite(pre) || !float.IsFinite(post))
            return false;
        marker = new DemoMarker(id, tick, source, kind, label, author, Math.Max(0f, pre), Math.Max(0f, post));
        return true;
    }

    public static void WriteRosterEntry(BitWriter w, in DemoRosterEntry e)
    {
        w.WriteByte((byte)RelayMessageId.RosterEntry);
        w.WriteUShort(e.NetId);
        RelayCodec.WriteBounded(w, e.Name, RelayProtocol.MaxNameBytes);
        w.WriteSByte(e.Team);
        RelayCodec.WriteBounded(w, e.Model, RelayProtocol.MaxNameBytes);
        w.WriteByte(e.Colormap);
    }

    public static bool TryReadRosterEntry(ref BitReader r, out DemoRosterEntry entry)
    {
        entry = default;
        int netId = r.ReadUShort();
        if (!RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxNameBytes, out string name))
            return false;
        int team = r.ReadSByte();
        if (!RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxNameBytes, out string model))
            return false;
        int colormap = r.ReadByte();
        if (r.BadRead || r.Remaining != 0)
            return false;
        entry = new DemoRosterEntry(netId, name, team, model, colormap);
        return true;
    }

    /// <summary>Relay → server: the low 32 bits of the cumulative feed bytes received. Wrap-around is fine: the
    /// server only ever subtracts two of these, and the window is far below 4 GiB.</summary>
    public static void WriteAck(BitWriter w, uint bytesReceived)
    {
        w.WriteByte((byte)RelayMessageId.Ack);
        w.WriteULong(bytesReceived);
    }

    public static bool TryReadAck(ref BitReader r, out uint bytesReceived)
    {
        bytesReceived = r.ReadULong();
        return !r.BadRead && r.Remaining == 0;
    }
}
