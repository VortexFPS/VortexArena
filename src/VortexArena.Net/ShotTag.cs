using System;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>
/// How the server tells the shooter which of their input commands an effect or a sound belongs to, so that
/// their client can leave out what it has already shown for that command. Only the shooter's own copy of an
/// event carries it: for everyone else the event stands alone.
///
/// The wire holds the low 16 bits of the command's sequence number. The client knows its newest command and
/// rebuilds the rest; the server never answers a command 65,000 commands late. What one of the command's
/// projectiles did later also carries that projectile's number (<see cref="WeaponShot.Index"/>).
/// </summary>
public static class ShotTag
{
    /// <summary>
    /// Stands in place of an effect id in an event bundle: the effects after it belong to the command it names,
    /// until the next one. The effect registry has at most 256 ids and 0xFFFF and 0xFFFE are taken
    /// (<c>EffectNetProtocol.ByNameSentinelId</c>, <see cref="AttachedDamageWire.EffectRecordId"/>).
    /// </summary>
    public const int EffectRecordId = 0xFFFD;

    /// <summary>The bytes of a marker, its id and length included.</summary>
    public const int EffectRecordSize = 2 + 2 + BodySize;

    private const int BodySize = 3;
    private const int Present = 0x10000;
    private const int FlagPresent = 1 << 0;
    private const int FlagOwnFlash = 1 << 1;
    private const int FlagsIndexShift = 2;
    private const int TagIndexShift = 17;

    /// <summary>The tag for command <paramref name="seq"/>, or for its projectile number <paramref name="index"/>;
    /// 0 when there is no command.</summary>
    public static int For(uint seq, int index = 0) => seq == 0 ? 0 : FromWire((int)(seq & 0xFFFF), index);

    /// <summary>The tag for what is acting on this thread right now.</summary>
    public static int Current => For(WeaponShot.Seq, WeaponShot.Index);

    /// <summary>The tag that carries these 16 bits and this projectile number.</summary>
    public static int FromWire(int low, int index = 0)
        => Present | (low & 0xFFFF) | (index & WeaponShot.MaxProjectiles) << TagIndexShift;

    /// <summary>Which of the command's projectiles <paramref name="tag"/> names, 0 for the command itself.</summary>
    public static int IndexOf(int tag) => tag >> TagIndexShift;

    /// <summary>The command <paramref name="tag"/> names, given the newest one issued. 0 for no tag.</summary>
    public static uint Resolve(int tag, uint newest)
        => tag == 0 ? 0 : newest - ((newest - (uint)(tag & 0xFFFF)) & 0xFFFF);

    /// <summary>
    /// Write a marker into an event bundle. <paramref name="ownFlash"/> marks the shooter's own muzzle flash,
    /// which everybody else sees on the gun in the world but the shooter sees on the gun in their hands.
    /// </summary>
    public static void WriteEffectRecord(BitWriter w, int tag, bool ownFlash)
    {
        w.WriteUShort(EffectRecordId);
        w.WriteUShort(BodySize);
        w.WriteUShort(tag & 0xFFFF);
        w.WriteByte((tag != 0 ? FlagPresent : 0) | (ownFlash ? FlagOwnFlash : 0) | IndexOf(tag) << FlagsIndexShift);
    }

    /// <summary>Read the body of a marker. A damaged one reads as "no command".</summary>
    public static (int Tag, bool OwnFlash) ReadEffectRecord(ReadOnlySpan<byte> body)
    {
        var r = new BitReader(body);
        int low = r.ReadUShort();
        int flags = r.ReadByte();
        return r.BadRead || (flags & FlagPresent) == 0
            ? (0, false)
            : (FromWire(low, flags >> FlagsIndexShift), (flags & FlagOwnFlash) != 0);
    }
}
