using System;
using System.Buffers.Binary;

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
/// What the server records (the three <c>IDemoSink.RecordEventPacket</c> taps in <c>ServerNet</c>, traced
/// 2026-12-16): <c>FlushEffects</c> → EventBundle, <c>FlushSounds</c> → SoundBundle, <c>FlushNotifications</c>
/// → ReliableBundle. Only the sound record holds an entity id (<see cref="SoundWire.SourceNetId"/>); effects
/// carry positions, notifications carry names. Fireball blasts and attached-damage hits (which DO name a target)
/// are not tapped yet; when format v3 adds them, they get a case here. Anything else passes through unchanged so
/// a future packet type degrades to "plays, ids unmapped" instead of failing.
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
        return kind;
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
}
