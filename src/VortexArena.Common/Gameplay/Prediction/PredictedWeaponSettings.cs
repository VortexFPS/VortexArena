namespace VortexArena.Common.Gameplay.Prediction;

/// <summary>
/// Names every setting the shared weapon code reads. A client that predicts its own shots needs the server's
/// values of these, so the server sends them (<c>WeaponBalanceBlock</c> in VortexArena.Net) and watches them for
/// changes. When weapon code starts reading a new setting outside <c>g_balance_&lt;weapon&gt;_*</c>, add it here, or
/// remote clients will predict with their own value.
/// </summary>
public static class PredictedWeaponSettings
{
    public const int MaxNameLength = 128;

    private const string BalancePrefix = "g_balance_";

    /// <summary>Settings outside <c>g_balance_&lt;weapon&gt;_</c> that change what a shot does or whether it is predicted.</summary>
    public static readonly string[] ExtraNames =
    {
        // Where a shot starts and how it is aimed (WeaponFiring.SetupShot).
        "g_trueaim_minrange", "g_shootfromeye", "g_shootfromcenter", "g_shootfromfixedorigin", "g_norecoil",
        "g_casings",
        // Global weapon multipliers (WeaponFireGate / WeaponFiring).
        "g_weaponratefactor", "g_weaponspeedfactor", "g_weaponspreadfactor", "g_weapondamagefactor",
        "g_weaponforcefactor",
        // The most ammo a player keeps; a shot taken with more than that brings it down to this.
        "g_pickup_shells_max", "g_pickup_nails_max", "g_pickup_rockets_max", "g_pickup_cells_max",
        // Bullets.
        "g_hitscan_spread_style",
        "g_ballistics_solidpenetration_exponent", "g_ballistics_penetrate_clips", "g_ballistics_mindistance",
        "g_ballistics_density_corpse", "g_ballistics_density_player",
        // Projectiles and their explosions.
        "g_projectiles_newton_style", "g_projectiles_newton_style_2_minfactor",
        "g_projectiles_newton_style_2_maxfactor", "g_projectiles_keep_owner", "g_projectiles_interact",
        "g_projectiles_damage",
        "g_throughfloor_damage", "g_throughfloor_force", "g_throughfloor_damage_max_stddev",
        "g_throughfloor_force_max_stddev", "g_throughfloor_min_steps_player", "g_throughfloor_max_steps_player",
        "g_throughfloor_min_steps_other", "g_throughfloor_max_steps_other",
        "g_player_damageplayercenter", "g_player_damageforcescale", "g_maxpushtime",
        "g_balance_damagepush_speedfactor", "g_balance_selfdamagepercent",
        // What a hit does to the person hit (PredictedHits).
        "g_spawnshield_blockdamage", "g_balance_armor_blockpercent", "g_balance_powerup_invincible_takedamage",
        "g_buffs_resistance_blockpercent", "g_overkill", "g_overkill_blaster_keepdamage",
        "g_instagib_blaster_keepdamage", "sv_damagetext",
        // Modes that change what a weapon does.
        "g_instagib", "g_rm", "g_rm_damage", "g_rm_edgedamage", "g_rm_force", "g_rm_radius", "g_rm_laser",
        "g_rm_laser_count", "g_rm_laser_damage", "g_rm_laser_force", "g_rm_laser_lifetime", "g_rm_laser_radius",
        "g_rm_laser_rapid", "g_rm_laser_rapid_delay", "g_rm_laser_rapid_refire", "g_rm_laser_refire",
        "g_rm_laser_speed", "g_rm_laser_spread", "g_rm_laser_spread_random", "g_rm_laser_zspread",
        // The server's say over prediction (section 7).
        "sv_predict_weapons", "sv_predict_hits", "sv_predict_kills", "sv_predict_spread",
        "sv_projectile_forward_max",
    };

    private static readonly HashSet<string> Extra = new(ExtraNames, StringComparer.Ordinal);

    /// <summary>
    /// Whether something is predicted, given one of the server's <c>sv_predict_*</c> settings (0 = never,
    /// 1 = the player decides, 2 = always) and what the player chose.
    /// </summary>
    public static bool Allows(float server, bool player) => (int)server >= 2 || ((int)server == 1 && player);

    /// <summary>Whether <paramref name="name"/> is one of these settings. Used on both ends.</summary>
    public static bool Covers(string name)
    {
        if (Extra.Contains(name))
            return true;
        if (!name.StartsWith(BalancePrefix, StringComparison.Ordinal) || name.Length > MaxNameLength)
            return false;

        ReadOnlySpan<char> rest = name.AsSpan(BalancePrefix.Length);
        foreach (Weapon weapon in Weapons.All)
        {
            string net = weapon.NetName;
            if (net.Length > 0 && rest.Length > net.Length + 1 && rest[net.Length] == '_'
                && rest.StartsWith(net, StringComparison.Ordinal))
            {
                foreach (char c in rest)
                    if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                        return false;
                return true;
            }
        }
        return false;
    }
}
