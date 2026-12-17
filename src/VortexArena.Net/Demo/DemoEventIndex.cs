using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace VortexArena.Net.Demo;

/// <summary>What a recorded event packet is, by its leading NetControl byte (see <see cref="DemoEventIndex"/>).</summary>
public enum DemoEventKind : byte
{
    /// <summary>A control byte this decoder does not know. Played back byte for byte.</summary>
    Unknown = 0,

    /// <summary><c>NetControl.EventBundle</c>: registered/by-name effects (origin, velocity, colours, count).
    /// Carries no entity reference.</summary>
    EffectBundle,

    /// <summary><c>NetControl.ReliableBundle</c>: broadcast notifications (kill feed, captures). Names travel
    /// as strings, so it carries no entity reference either.</summary>
    ReliableBundle,

    /// <summary><c>NetControl.SoundBundle</c>: positional sounds. Each record names its SOURCE entity, which
    /// keys looping sounds and stops on the client.</summary>
    SoundBundle,

    /// <summary>[T78] <c>NetControl.ServerPrint</c>: one chat line (public, or team/spectator in a server demo —
    /// <see cref="DemoChatPolicy"/>). Text only, no entity reference. Playback re-tags it as
    /// <see cref="ReplayChat"/> so the viewer can tell recorded chat from the replay session's own prints.</summary>
    ChatPrint,

    /// <summary>[T78] <c>NetControl.ReplayChat</c>: a recorded chat line as a replay host re-sends it.</summary>
    ReplayChat,

    /// <summary>[T78] <c>NetControl.FireballBlast</c>: the Fireball BFG sphere (origin + radius, no entity
    /// reference). A transient effect: replayed on forward play, cleared by a seek, never rebuilt.</summary>
    FireballBlast,
}

/// <summary>
/// The minimal decode layer over recorded event packets (planning/specs/demo-replay-and-spectator.md §15: events
/// are stored as raw wire packets and anything that reads deeper goes through this index). Its one job in [T76]
/// is to keep entity references inside event packets in the SAME id space as the injected snapshot.
///
/// Why: playback offsets recorded player ids by <see cref="DemoFormat.ReplayPlayerIdOffset"/> so they never
/// collide with the replay host's own viewer ids, but the packets used to be re-broadcast byte for byte. A
/// recorded player #1 then shares an id with the local viewer: their Arc loop follows the viewer's camera, and no
/// recorded emitter's loop follows its entity. Every entity reference must go through the same remap.
///
/// What the server records (the <c>IDemoSink.RecordEventPacket</c> taps in <c>ServerNet</c>, traced
/// 2026-12-16): <c>FlushEffects</c> → EventBundle, <c>FlushSounds</c> → SoundBundle, <c>FlushNotifications</c>
/// → ReliableBundle, and since [T78] <c>FlushFireballBlasts</c> → FireballBlast and chat → ServerPrint. Only the
/// sound record holds an entity id (<see cref="SoundWire.SourceNetId"/>); effects and blasts carry positions,
/// notifications and chat carry names. [T78 recorder gaps] Attached-damage hits ride the effect bundle as
/// <see cref="AttachedDamageWire"/> records (record id <see cref="AttachedDamageWire.EffectRecordId"/>), which DO name a
/// target and carry a snapshot time: both are patched here. Anything else passes through unchanged so a future packet
/// type degrades to "plays, ids unmapped" instead of failing.
///
/// Patches in place rather than decode-and-reencode: <see cref="SoundWire"/>'s pitch byte does not survive a
/// float round trip exactly (0.29 × 100 truncates to 28), and a replay must send what the match sent.
/// </summary>
public static class DemoEventIndex
{
    // Mirrors of game/net/NetProtocol.cs NetControl (that enum lives in the Godot assembly, which this pure
    // library cannot reference — the same arrangement as DemoFormat.LiveEntityIdBase mirroring EntityNetBase).
    // NetGame.Replay checks them against the real enum when a replay opens, so a renumbering is caught loudly.
    public const byte ControlEventBundle = 12;
    public const byte ControlReliableBundle = 13;
    public const byte ControlSoundBundle = 14;
    public const byte ControlServerPrint = 16;
    public const byte ControlFireballBlast = 28;
    /// <summary>[T78] The replay-only re-tag of a recorded <see cref="ControlServerPrint"/> (mirror of
    /// <c>NetControl.ReplayChat</c>).</summary>
    public const byte ControlReplayChat = 41;

    /// <summary>Classify a recorded event packet by its leading control byte.</summary>
    public static DemoEventKind Classify(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty)
            return DemoEventKind.Unknown;
        return packet[0] switch
        {
            ControlEventBundle => DemoEventKind.EffectBundle,
            ControlReliableBundle => DemoEventKind.ReliableBundle,
            ControlSoundBundle => DemoEventKind.SoundBundle,
            ControlServerPrint => DemoEventKind.ChatPrint,
            ControlReplayChat => DemoEventKind.ReplayChat,
            ControlFireballBlast => DemoEventKind.FireballBlast,
            _ => DemoEventKind.Unknown,
        };
    }

    /// <summary>
    /// Rewrite every entity reference in <paramref name="packet"/> through <paramref name="remap"/>, in place.
    /// Returns the packet's kind; <see cref="DemoEventKind.Unknown"/> means nothing was touched. An id of 0
    /// ("no entity") is never passed to the remap. A truncated record stops the walk: the records before it are
    /// patched, the rest is left exactly as recorded (the client's own BadRead guard drops it the same way).
    /// </summary>
    public static DemoEventKind RemapEntityIds(Span<byte> packet, Func<int, int> remap)
    {
        DemoEventKind kind = Classify(packet);
        if (kind == DemoEventKind.SoundBundle)
            RemapSoundBundle(packet, remap);
        else if (kind == DemoEventKind.EffectBundle)
            PatchAttachedDamage(packet, remap, 0.0);
        return kind;
    }

    /// <summary>
    /// [T78 recorder gaps] Move the snapshot time of every attached-damage record in an effect bundle by
    /// <paramref name="offset"/> (the recording's clock onto the replay world's), in place. The viewer applies a hit
    /// once its own server time reaches that stamp, so an unrebased stamp would hold the hit back (or fire it at once)
    /// by the gap between the two clocks. Returns whether the packet was an effect bundle.
    /// </summary>
    public static bool RebaseEventTimes(Span<byte> packet, double offset)
    {
        if (Classify(packet) != DemoEventKind.EffectBundle)
            return false;
        PatchAttachedDamage(packet, null, offset);
        return true;
    }

    // EventBundle: control byte, ushort count, then records of (ushort id, ushort bodyLength, body). Only the attached
    // damage record names an entity: body = ushort target, ushort weapon, vec3 offset, byte damage, float time, bool.
    private const int AttachedDamageTimeAt = 2 + 2 + 12 + 1;

    private static void PatchAttachedDamage(Span<byte> packet, Func<int, int>? remap, double offset)
    {
        var r = new BitReader(packet[1..]);
        int count = r.ReadUShort();
        for (int i = 0; i < count && !r.BadRead; i++)
        {
            int id = r.ReadUShort();
            int length = r.ReadUShort();
            int bodyAt = 1 + r.Position;     // +1: the reader started past the control byte
            r.ReadBytes(length);
            if (r.BadRead)
                return;
            if (id != AttachedDamageWire.EffectRecordId || length != AttachedDamageWire.BodyLength)
                continue;
            Span<byte> body = packet.Slice(bodyAt, length);
            if (remap is not null)
            {
                int target = BinaryPrimitives.ReadUInt16LittleEndian(body);
                if (target != 0)
                    BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)remap(target));
            }
            if (offset != 0.0)
            {
                Span<byte> time = body.Slice(AttachedDamageTimeAt, 4);
                float t = BinaryPrimitives.ReadSingleLittleEndian(time);
                if (float.IsFinite(t))
                    BinaryPrimitives.WriteSingleLittleEndian(time, (float)(t + offset));
            }
        }
    }

    // SoundBundle: control byte, ushort count, then SoundWire records (see SoundWire.Write for the layout).
    private static void RemapSoundBundle(Span<byte> packet, Func<int, int> remap)
    {
        var r = new BitReader(packet[1..]);
        int count = r.ReadUShort();
        for (int i = 0; i < count && !r.BadRead; i++)
        {
            r.ReadBytes(r.ReadUShort());         // sample (length-prefixed UTF-8; skipped, not decoded)
            r.ReadBytes(5 * sizeof(float));      // origin xyz, volume, attenuation
            r.ReadSByte();                       // channel
            int idAt = 1 + r.Position;           // +1: the reader started past the control byte
            int id = r.ReadUShort();
            int flags = r.ReadByte();
            if ((flags & 4) != 0)                // SoundWire.FlagPitch
                r.ReadByte();
            if (r.BadRead)
                return;
            if (id != 0)
                BinaryPrimitives.WriteUInt16LittleEndian(packet.Slice(idAt, 2), (ushort)remap(id));
        }
    }

    /// <summary>[T78] Decode every record of a SoundBundle packet (control byte included) into
    /// <paramref name="into"/>, stopping at a truncated record. Returns false for any other packet kind. The loop
    /// index uses it at record time and for the window fallback; nothing here is re-encoded onto the wire.</summary>
    public static bool ReadSounds(ReadOnlySpan<byte> packet, List<SoundWire> into)
    {
        if (Classify(packet) != DemoEventKind.SoundBundle)
            return false;
        var r = new BitReader(packet[1..]);
        int count = r.ReadUShort();
        for (int i = 0; i < count && !r.BadRead; i++)
        {
            SoundWire s = SoundWire.Read(ref r);
            if (r.BadRead)
                break;
            into.Add(s);
        }
        return true;
    }

    /// <summary>[T78] The loop records that restart <paramref name="loops"/> on a viewer, as ONE SoundBundle packet
    /// with each emitter id passed through <paramref name="remap"/> (the replay id space). Null when there is
    /// nothing to restart.</summary>
    public static byte[]? EncodeLoopBundle(IReadOnlyList<DemoLoopInterval> loops, Func<int, int> remap)
    {
        if (loops.Count == 0)
            return null;
        var w = new BitWriter(16 + loops.Count * 48);
        w.WriteByte(ControlSoundBundle);
        int n = Math.Min(loops.Count, ushort.MaxValue);
        w.WriteUShort(n);
        for (int i = 0; i < n; i++)
        {
            DemoLoopInterval l = loops[i];
            new SoundWire
            {
                Sample = l.Sample,
                Origin = l.Origin,
                Volume = l.Volume,
                Attenuation = l.Attenuation,
                Channel = l.Channel,
                SourceNetId = l.SourceNetId != 0 ? remap(l.SourceNetId) : 0,
                Loop = true,
                Pitch = 1f,
            }.Write(w);
        }
        return w.ToArray();
    }

    /// <summary>[T78] Re-tag a recorded chat line (<see cref="ControlServerPrint"/>) as
    /// <see cref="ControlReplayChat"/>, in place. Returns whether it was one.</summary>
    public static bool RetagChat(Span<byte> packet)
    {
        if (packet.IsEmpty || packet[0] != ControlServerPrint)
            return false;
        packet[0] = ControlReplayChat;
        return true;
    }

    /// <summary>[T78] The chat line a ServerPrint / ReplayChat packet carries, or null.</summary>
    public static string? ReadChatLine(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty || (packet[0] != ControlServerPrint && packet[0] != ControlReplayChat))
            return null;
        var r = new BitReader(packet[1..]);
        string line = r.ReadString();
        return r.BadRead ? null : line;
    }

    /// <summary>[T78] A ServerPrint packet for one chat line (what <c>ServerNet.SendPrint</c> writes).</summary>
    public static byte[] EncodeChat(string line, byte control = ControlServerPrint)
    {
        var w = new BitWriter(8 + (line?.Length ?? 0) * 2);
        w.WriteByte(control);
        w.WriteString(line);
        return w.ToArray();
    }
}
