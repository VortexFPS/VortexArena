namespace VortexArena.Net;

/// <summary>Who killed the player this is sent to, and with which weapon (-1 = not a weapon, or not known).</summary>
public readonly record struct KilledBy(int KillerNetId, int WeaponId);

/// <summary>The body of the server's "this player killed you" message. The obituary the victim also gets carries
/// names only, and two players may share one, so the death camera needs the id.</summary>
public static class KilledByWire
{
    private const int NoWeapon = ushort.MaxValue;

    public static void Write(BitWriter writer, KilledBy kill)
    {
        writer.WriteUShort((ushort)kill.KillerNetId);
        writer.WriteUShort((ushort)(kill.WeaponId is >= 0 and < NoWeapon ? kill.WeaponId : NoWeapon));
    }

    /// <summary>Null for anything malformed. Later versions may append fields.</summary>
    public static KilledBy? Read(ref BitReader reader)
    {
        int killer = reader.ReadUShort();
        int weapon = reader.ReadUShort();
        if (reader.BadRead || killer == 0)
            return null;
        return new KilledBy(killer, weapon == NoWeapon ? -1 : weapon);
    }
}
