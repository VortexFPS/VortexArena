using System;
using System.Collections.Generic;

namespace VortexArena.Net.Replay;

/// <summary>One recorded packet to re-apply silently after a discontinuity, and how long before the new playhead
/// it originally fired (so a kill-feed line that was 4 s old at the target time is shown 4 s into its fade).</summary>
public readonly record struct ReplayRebuildRecord(float AgeSeconds, byte[] Packet);

/// <summary>A decoded <see cref="ReplayDiscontinuityWire"/> marker.</summary>
public sealed class ReplayDiscontinuityMarker
{
    public ReplayDiscontinuity Discontinuity { get; init; }

    /// <summary>Oldest first, the order they originally fired in.</summary>
    public IReadOnlyList<ReplayRebuildRecord> Rebuild { get; init; } = Array.Empty<ReplayRebuildRecord>();
}

/// <summary>
/// [T76] The networked "the playhead jumped" marker (spec §7). It travels in the replay host's ordinary event stream
/// (reliable), so it reaches every viewer the same way recorded events do: the in-process listen-server viewer
/// today, a remote relay viewer (T80) later. A host-side callback would only have reached the first.
///
/// Why one packet carries both the marker and the rebuild window: the viewer must clear its transients and THEN
/// re-apply the recent notifications, in that order, with nothing from the new playhead landing in between. Inside
/// one reliable packet that order cannot be broken by the transport.
///
/// Layout (little-endian): control byte, kind byte, int generation, float from, float to, ushort count, then per
/// record: float age, ushort length, bytes. Only notification packets ride the rebuild (effects and one-shot sounds
/// are exactly what a seek must NOT replay), so the window stays small; <see cref="MaxRecordBytes"/> caps it anyway,
/// keeping the newest records when it has to drop some.
/// </summary>
public static class ReplayDiscontinuityWire
{
    /// <summary>Mirror of <c>game/net/NetProtocol.cs NetControl.ReplayDiscontinuity</c> (that enum lives in the Godot
    /// assembly). <c>NetGame.Replay</c> checks it against the real enum when a replay opens, like
    /// <c>DemoEventIndex</c>'s mirrors.</summary>
    public const byte ControlReplayDiscontinuity = 40;

    /// <summary>Total rebuild payload cap. Reliable packets fragment fine, but a minute-long rebuild window on a
    /// spammy server should not turn every scrub-bar drag into a multi-hundred-kilobyte burst.</summary>
    public const int MaxRecordBytes = 48 * 1024;

    /// <summary>Encode a marker. Records beyond <see cref="MaxRecordBytes"/> (or 65535 entries) are dropped oldest
    /// first; a single record larger than 65535 bytes cannot be framed and is skipped.</summary>
    public static byte[] Encode(in ReplayDiscontinuity d, IReadOnlyList<ReplayRebuildRecord>? rebuild)
    {
        int first = 0;
        int count = 0;
        if (rebuild is { Count: > 0 })
        {
            int bytes = 0;
            first = rebuild.Count;
            for (int i = rebuild.Count - 1; i >= 0; i--)
            {
                int len = rebuild[i].Packet.Length;
                if (len > ushort.MaxValue)
                    continue;
                if (bytes + len > MaxRecordBytes || count == ushort.MaxValue)
                    break;
                bytes += len;
                count++;
                first = i;
            }
        }

        var w = new BitWriter(32 + count * 8);
        w.WriteByte(ControlReplayDiscontinuity);
        w.WriteByte((byte)d.Kind);
        w.WriteLong(d.Generation);
        w.WriteFloat((float)d.FromSeconds);
        w.WriteFloat((float)d.ToSeconds);
        int countAt = w.Length;
        w.WriteUShort(0);
        int written = 0;
        if (rebuild is not null)
        {
            for (int i = first; i < rebuild.Count && written < count; i++)
            {
                ReplayRebuildRecord r = rebuild[i];
                if (r.Packet.Length > ushort.MaxValue)
                    continue;
                w.WriteFloat(r.AgeSeconds);
                w.WriteUShort(r.Packet.Length);
                w.WriteBytes(r.Packet);
                written++;
            }
        }
        byte[] packet = w.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(countAt, 2), (ushort)written);
        return packet;
    }

    /// <summary>Decode a marker (leading control byte included). Null for anything malformed: a truncated record, an
    /// unknown kind, a non-finite time or age. A viewer drops a bad marker rather than half-applying it.</summary>
    public static ReplayDiscontinuityMarker? Decode(ReadOnlySpan<byte> packet)
    {
        var r = new BitReader(packet);
        if (r.ReadByte() != ControlReplayDiscontinuity)
            return null;
        var kind = (ReplayDiscontinuityKind)r.ReadByte();
        int generation = r.ReadLong();
        float from = r.ReadFloat();
        float to = r.ReadFloat();
        int count = r.ReadUShort();
        if (r.BadRead || !Enum.IsDefined(kind) || !float.IsFinite(from) || !float.IsFinite(to))
            return null;
        var records = new List<ReplayRebuildRecord>(Math.Min(count, 256));
        for (int i = 0; i < count; i++)
        {
            float age = r.ReadFloat();
            int len = r.ReadUShort();
            ReadOnlySpan<byte> body = r.ReadBytes(len);
            if (r.BadRead || !float.IsFinite(age))
                return null;
            records.Add(new ReplayRebuildRecord(Math.Max(0f, age), body.ToArray()));
        }
        if (r.Remaining != 0)
            return null;
        return new ReplayDiscontinuityMarker
        {
            Discontinuity = new ReplayDiscontinuity(kind, generation, from, to),
            Rebuild = records,
        };
    }
}
