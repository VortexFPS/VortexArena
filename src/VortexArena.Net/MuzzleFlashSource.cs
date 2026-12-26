using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>
/// Optional tail of a length-framed point effect. Older readers stop after the count and
/// still render particles. Only the server resolves the shooter to a network entity id.
/// </summary>
public readonly record struct MuzzleFlashSource(int ShooterId, int WeaponId, FireMode Mode)
{
    public const int Flag = 1 << 5;
    public const int Size = 5;

    public void Write(BitWriter writer)
    {
        writer.WriteUShort(ShooterId);
        writer.WriteUShort(WeaponId);
        writer.WriteByte((byte)Mode);
    }

    public static MuzzleFlashSource Read(ref BitReader reader, int flags)
    {
        if ((flags & Flag) == 0) return default;
        int shooter = reader.ReadUShort();
        int weapon = reader.ReadUShort();
        int mode = reader.ReadByte();
        return reader.BadRead || mode > 1 ? default : new(shooter, weapon, (FireMode)mode);
    }
}
