namespace VortexArena.Common.Gameplay;

/// <summary>
/// Xonotic's W_MuzzleFlash selects the firing attack's particle effect and optional model together.
/// Empty strings mean no effect or MDL_Null. A declared model alone (e.g. nexflash.md3) doesn't attach it.
/// </summary>
public readonly record struct WeaponFlash(string Effect, string Model = "")
{
    // Send by effectinfo name to avoid changing the shared effect registry handshake.
    public const string HeavyMachinegunEffect = "hmg_muzzleflash";
    public const string BulletModel = "models/uziflash.md3";
    public const string RocketModel = "models/flash.md3";

    public static WeaponFlash For(Weapon weapon, FireMode mode)
    {
        string name = weapon.NetName;
        bool secondary = mode == FireMode.Secondary;
        if (secondary && name is "okmachinegun" or "okhmg" or "okshotgun" or "oknex" or "okrpc")
            return new("BLASTER_MUZZLEFLASH"); // shared blaster jump

        return name switch
        {
            "blaster" => new("BLASTER_MUZZLEFLASH"),
            "vortex" or "vaporizer" or "oknex" => new("VORTEX_MUZZLEFLASH"),
            "devastator" or "minelayer" or "okrpc" => new("ROCKET_MUZZLEFLASH", RocketModel),
            "mortar" => new("GRENADE_MUZZLEFLASH"),
            "machinegun" or "okmachinegun" => new("MACHINEGUN_MUZZLEFLASH", BulletModel),
            "okhmg" => new(HeavyMachinegunEffect, BulletModel),
            "electro" => new("ELECTRO_MUZZLEFLASH"),
            "crylink" => new("CRYLINK_MUZZLEFLASH"),
            "shotgun" => new("SHOTGUN_MUZZLEFLASH", BulletModel),
            "hagar" => new("HAGAR_MUZZLEFLASH"),
            "arc" when secondary && weapon is Arc { BoltEnabled: true } => new("ARC_MUZZLEFLASH"),
            "rifle" => new("RIFLE_MUZZLEFLASH"),
            "seeker" when !secondary && weapon is Seeker { Type: 1 } => new("SEEKER_MUZZLEFLASH"),
            "seeker" when secondary && weapon is Seeker { Type: not 1 } => new("HAGAR_MUZZLEFLASH"), // FLAC
            "hook" => new("HOOK_MUZZLEFLASH"),
            "hlac" => new("GREEN_HLAC_MUZZLEFLASH"),
            "fireball" => new("FIREBALL_MUZZLEFLASH"),
            // Tag shots, the continuous Arc beam, Tuba, Porto and Overkill Shotgun have no discrete flash.
            _ => new(""),
        };
    }
}
