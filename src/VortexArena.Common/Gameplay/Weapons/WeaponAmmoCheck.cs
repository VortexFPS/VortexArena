namespace VortexArena.Common.Gameplay;

/// <summary>
/// Shared client-side fire-prediction ammo check used by <c>NetGame.HasAmmoNow</c> so listen hosts and pure
/// remote clients apply identical rules from one coherent owner snapshot.
/// </summary>
public static class WeaponAmmoCheck
{
    public static bool CanPredictFire(
        Weapon? weapon,
        bool secondary,
        bool unlimited,
        float clipSize,
        float clipLoad,
        float reserve)
    {
        if (weapon is null || weapon.AmmoType == ResourceType.None)
            return true;

        if (weapon is Shotgun sgSecondary && secondary)
        {
            if (sgSecondary.Secondary.Secondary == 1)
                return true; // melee slap consumes no shells
            if (sgSecondary.Secondary.Secondary != 2)
                return false; // secondary disabled (0 or unsupported)
            // mode 2 (triple-shot) falls through to the primary shell-cost check below
        }

        if (weapon is not (Electro or Crylink or Shotgun))
            return unlimited || clipLoad > 0f || reserve > 0f;

        float cost = weapon switch
        {
            Electro e => secondary ? e.Secondary.Ammo : e.Primary.Ammo,
            Crylink c => secondary ? c.Secondary.Ammo : c.Primary.Ammo,
            Shotgun sg => sg.Primary.Ammo,
            _ => 0f,
        };

        // Unlimited ammo covers the reserve, but a magazine still has to reload when clipSize > 0.
        if (clipSize > 0f && clipLoad < cost)
            return false;

        float required = secondary && weapon is Electro electro ? electro.SecondaryAmmoRequired : cost;
        return unlimited || clipLoad >= required || reserve >= required;
    }
}
