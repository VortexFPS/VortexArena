using System;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Damage;
using VortexArena.Common.Gameplay.Scoring;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>
/// The damage system of the client's own predicted shots. It hurts nobody: it works out how much the server will
/// say the hit did, shows the blood, and notes the hit for the sound and the damage number
/// (planning/specs/predicted-weapons.md, section 5).
///
/// <para>The amount is the damage before armor, after everything the client can know about: the server's weapon
/// multiplier, what mutators do to this player's damage (sent by the server), and the shield or buff on the target,
/// which everybody can see. That is what the server's hit sound counts too.</para>
///
/// <para>Hits on teammates are left to the server, whose rules for them are its own business.</para>
/// </summary>
public sealed class PredictedHits : IDamageSystem
{
    private readonly RemotePlayerStandIns _others;
    private readonly Player _player;
    private readonly PredictedHitLedger _ledger;

    public PredictedHits(RemotePlayerStandIns others, Player player, PredictedHitLedger ledger)
    {
        _others = others;
        _player = player;
        _ledger = ledger;
    }

    /// <summary>Show hits before the server confirms them (<c>cl_predict_hits</c> and <c>sv_predict_hits</c>).</summary>
    public bool Enabled { get; set; }

    /// <summary>Include hits during projectile flight before server acknowledgement (cl_predict_projectile_hits).</summary>
    public bool ProjectileHits { get; set; }

    /// <summary>Also announce kills ahead (<c>cl_predict_kills</c> and <c>sv_predict_kills</c>).</summary>
    public bool Kills { get; set; }

    /// <summary>Let the player's own explosions push them at once (<c>cl_predict_push</c>).</summary>
    public bool PushSelf { get; set; }

    /// <summary>Where those pushes go. Null when nobody works out the player's movement.</summary>
    public PredictedPushes? Pushes { get; set; }

    /// <summary>
    /// Leave everybody else to the server. Set for a projectile once the server flies it as well: from then on its
    /// word is there as soon as the hit is (section 5.3).
    /// </summary>
    public bool OnlySelf { get; set; }

    /// <summary>Raised for a predicted kill with the victim's network id, and whether they were typing.</summary>
    public Action<int, bool>? Killed { get; set; }

    float IDamageSystem.Apply(in DamageInfo info)
    {
        Entity target = info.Target;
        if (ReferenceEquals(target, _player))
        {
            Push(info);
            return 0f;
        }
        // Predicted shootable projectiles (e.g. Hagar rockets setting each other off): route through their
        // MakeShootable shim using the server's replicated g_projectiles_damage gate and weapon damage factor.
        if (target.ShotIndex != 0 && target.GtEventDamage is not null)
        {
            if (!WeaponShot.DrewSecretly && !target.IsFreed && target.TakeDamage != DamageMode.No)
            {
                string dt = info.DeathType ?? DeathTypes.Generic;
                float dmg = info.Amount;
                System.Numerics.Vector3 force = info.Force;
                if (!DeathTypes.IsSpecial(dt))
                {
                    float factor = PredictionContext.Current?.DamageFactor ?? 1f;
                    dmg *= Setting("g_weapondamagefactor", 1f) * factor;
                    force *= Setting("g_weaponforcefactor", 1f) * factor;
                }
                target.GtEventDamage(target, info.Inflictor, info.Attacker, dt, dmg, info.HitLocation, force);
            }
            return 0f;
        }
        if (!Enabled || OnlySelf || WeaponShot.DrewSecretly || target.IsFreed || target.TakeDamage == DamageMode.No)
            return 0f;
        int id = _others.IdOf(target);
        if (id == 0 || (GameScores.Teamplay && Teams.SameTeam(target, _player)))
            return 0f;

        string type = info.DeathType ?? DeathTypes.Generic;
        string weaponName = DeathTypes.WeaponNetNameOf(type);
        float damage = info.Amount * Setting("g_weapondamagefactor", 1f) * (PredictionContext.Current?.DamageFactor ?? 1f)
            * TargetFactor(target);
        if (weaponName == "blaster" && BlasterIsHarmless())
            damage = 0f;
        if (!(damage > 0f) || !float.IsFinite(damage))
            return 0f;

        // The same effects in the same order as the server's DamageSystem.
        if (AttachedDamageHit.Create(target, type, info.HitLocation, damage) is { } attached)
            EffectEmitter.Sink.Emit(attached);
        bool alive = !target.IsCorpse && target.DeadState == DeadFlag.No && !_ledger.IsKilled(id);
        float felt = damage;
        if (alive && Has(target, StatusEffectsCatalog.SpawnShield)
            && Api.Cvars.GetFloat("g_spawnshield_blockdamage") is var block && block < 1f)
            felt *= 1f - Math.Clamp(block, 0f, 1f);
        EffectEmitter.GibHit(info.HitLocation, info.Force, Math.Clamp(felt, 0f, 200f) / 16f, target.Species);
        if (!alive)
            return 0f;

        uint seq = WeaponShot.Seq;
        double time = _player.WeaponClock;
        int weapon = Weapons.ByName(weaponName)?.RegistryId ?? -1;
        bool numbered = Api.Cvars.GetFloat("sv_damagetext") >= 2f // the server shows players their own numbers
            && (weaponName != "vaporizer" || Api.Cvars.GetFloat("g_instagib") == 0f);
        // On someone who is typing the server plays its own sound instead of the usual one.
        _ledger.Add(seq, time, id, weapon, target.ButtonChat ? 0f : damage, numbered ? felt : 0f, target.Origin);
        if (Kills && WouldKill(target, id, type))
        {
            _ledger.AddKill(seq, time, id);
            Killed?.Invoke(id, target.ButtonChat);
        }
        return 0f;
    }

    private void Push(in DamageInfo info)
    {
        if (!PushSelf || Pushes is not { } pushes || WeaponShot.DrewSecretly || !ReferenceEquals(info.Attacker, _player)
            || DamageSystem.OwnPush(_player, info.Force, PredictionContext.Current?.SelfForceFactor ?? 1f) is not { } delta
            || !pushes.Add(WeaponShot.Seq, WeaponShot.Index, delta))
            return;
        _player.Velocity += delta; // for the next explosion in the same step
        _player.Flags &= ~EntFlags.OnGround;
    }

    /// <summary>Whether everything predicted against the target since the last snapshot, this hit included, kills it.</summary>
    private bool WouldKill(Entity target, int id, string type)
    {
        float health = target.GetResource(ResourceType.Health);
        if (health <= 0f)
            return false; // the server did not tell
        float damage = _ledger.Unanswered(id);
        float armor = target.GetResource(ResourceType.Armor);
        float block = DeathTypes.BypassesArmor(type) || Api.Cvars.GetFloat("g_instagib") != 0f
            ? 0f : Setting("g_balance_armor_blockpercent", 0.7f);
        if (Api.Cvars.GetFloat("g_instagib") != 0f && armor > 0f)
            return false; // an extra life takes the hit
        return health - (damage - Math.Clamp(damage * block, 0f, armor)) <= 0f;
    }

    private static float TargetFactor(Entity target)
    {
        if (target.StatusEffects.Count == 0)
            return 1f;
        if (Has(target, StatusEffectsCatalog.Frozen))
            return 0f;
        float factor = 1f;
        if (Has(target, StatusEffectsCatalog.ByName("shield")))
            factor *= Setting("g_balance_powerup_invincible_takedamage", 0.33f);
        if (Has(target, StatusEffectsCatalog.ByName("buff_resistance")))
            factor *= 1f - Math.Clamp(Api.Cvars.GetFloat("g_buffs_resistance_blockpercent"), 0f, 1f);
        return factor;
    }

    private static bool BlasterIsHarmless()
        => (Api.Cvars.GetFloat("g_instagib") != 0f && Api.Cvars.GetFloat("g_instagib_blaster_keepdamage") == 0f)
        || (Api.Cvars.GetFloat("g_overkill") != 0f && Api.Cvars.GetFloat("g_overkill_blaster_keepdamage") == 0f);

    private static bool Has(Entity e, StatusEffectDef? effect) => effect is not null && StatusEffectsCatalog.Has(e, effect);

    /// <summary>A setting where 0 means "not set", as the server's damage code reads these.</summary>
    private static float Setting(string name, float fallback)
        => Api.Cvars.GetFloat(name) is var value && value != 0f ? value : fallback;
}
