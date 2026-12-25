using System.Numerics;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net;

/// <summary>
/// One floating damage number on its way to a player who may see it (QC write_damagetext).
/// </summary>
/// <param name="Target">The network id of who was hit. Numbers for the same target add up on the screen.</param>
/// <param name="Weapon">The registry id of the weapon, or -1 for anything else that hurts.</param>
/// <param name="Flags">The <see cref="DamageTextWire"/> flags.</param>
/// <param name="Position">Where the target was, for a client that does not have it.</param>
/// <param name="Shot">The <see cref="ShotTag"/> of the receiver's own shot that did it, 0 for none.</param>
public readonly record struct DamageNumberWire(int Target, int Weapon, int Flags, float Health, float Armor,
    float Potential, Vector3 Position, int Shot)
{
    /// <summary>The most bytes one takes on the wire.</summary>
    public const int MaxLength = 2 + 1 + 1 + 4 + 4 + 4 + 12 + 2 + 1;

    private const int FlagShot = 1 << 7; // free among the DamageTextWire flags
    private const int NoWeapon = 0xFF;

    public void Write(BitWriter w)
    {
        w.WriteUShort(Target);
        w.WriteByte(Weapon is >= 0 and < NoWeapon ? Weapon : NoWeapon);
        w.WriteByte((Flags & ~FlagShot) | (Shot != 0 ? FlagShot : 0));
        w.WriteFloat(Health);
        if ((Flags & DamageTextWire.FlagNoArmor) == 0)
            w.WriteFloat(Armor);
        if ((Flags & DamageTextWire.FlagNoPotential) == 0)
            w.WriteFloat(Potential);
        w.WriteVector(Position, NetPrecision.Float);
        if (Shot != 0)
        {
            w.WriteUShort(Shot & 0xFFFF);
            w.WriteByte(ShotTag.IndexOf(Shot));
        }
    }

    /// <summary>Read one, or null when it is damaged.</summary>
    public static DamageNumberWire? Read(ref BitReader r)
    {
        int target = r.ReadUShort();
        int weapon = r.ReadByte();
        int flags = r.ReadByte();
        float health = r.ReadFloat();
        float armor = (flags & DamageTextWire.FlagNoArmor) == 0 ? r.ReadFloat() : 0f;
        float potential = (flags & DamageTextWire.FlagNoPotential) == 0 ? r.ReadFloat() : health + armor;
        Vector3 position = r.ReadVector(NetPrecision.Float);
        int shot = (flags & FlagShot) != 0 ? ShotTag.FromWire(r.ReadUShort(), r.ReadByte()) : 0;
        if (r.BadRead || target == 0 || !float.IsFinite(health + armor + potential) || !float.IsFinite(position.LengthSquared()))
            return null;
        return new DamageNumberWire(target, weapon == NoWeapon ? -1 : weapon, flags & ~FlagShot, health, armor, potential, position, shot);
    }
}
