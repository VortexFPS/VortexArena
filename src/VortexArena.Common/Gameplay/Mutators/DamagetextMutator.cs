// Port of common/mutators/mutator/damagetext/sv_damagetext.qc + damagetext.qh (the SVQC producer).

using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Damage-text wire constants — port of common/mutators/mutator/damagetext/damagetext.qh. The flag bits and
/// the precision multiplier the server attaches to each floating-damage-number event.
/// </summary>
public static class DamageTextWire
{
    /// <summary>QC DAMAGETEXT_PRECISION_MULTIPLIER — fixed-point scale applied to the wire health/armor/potential.</summary>
    public const int PrecisionMultiplier = 128;
    /// <summary>QC DAMAGETEXT_SHORT_LIMIT — at/above this the value needs an int24 instead of a short (the BIG_* flags).</summary>
    public const float ShortLimit = 256f;

    public const int FlagSameTeam        = 1 << 0; // DTFLAG_SAMETEAM
    public const int FlagBigHealth       = 1 << 1; // DTFLAG_BIG_HEALTH
    public const int FlagBigArmor        = 1 << 2; // DTFLAG_BIG_ARMOR
    public const int FlagBigPotential    = 1 << 3; // DTFLAG_BIG_POTENTIAL
    public const int FlagNoArmor         = 1 << 4; // DTFLAG_NO_ARMOR
    public const int FlagNoPotential     = 1 << 5; // DTFLAG_NO_POTENTIAL
    public const int FlagStopAccumulation = 1 << 6; // DTFLAG_STOP_ACCUMULATION
}

/// <summary>
/// One floating-damage-number event ready to deliver to the client (the C# successor to the
/// <c>net_damagetext</c> temp entity QC writes in <c>write_damagetext</c>). Carries the hit target, the
/// deathtype, the computed flags, and the (un-multiplied) health/armor/potential damage. The client
/// <c>DamageTextLayer</c> consumes these (DrainPending) and draws the number at the target's location.
/// </summary>
public readonly struct DamageTextEvent
{
    public readonly Entity Attacker;      // QC realowner
    public readonly Entity Target;        // QC enemy / hit
    public readonly int Flags;            // QC dent_net_flags (DTFLAG_*)
    public readonly string DeathType;     // QC dent_net_deathtype (string tag in this port)
    public readonly float Health;         // QC dent_net_health (un-multiplied)
    public readonly float Armor;          // QC dent_net_armor
    public readonly float Potential;      // QC dent_net_potential
    public readonly Vector3 Position;     // where the target was
    /// <summary>The attacker's input command that did it (<see cref="WeaponShot.Seq"/>), 0 when it was no such shot.</summary>
    public readonly uint Seq;
    /// <summary>Which of that command's projectiles did it (<see cref="WeaponShot.Index"/>), 0 for the shot itself.</summary>
    public readonly int Index;

    public DamageTextEvent(Entity attacker, Entity target, int flags, string deathType,
        float health, float armor, float potential, uint seq = 0, int index = 0)
    {
        Attacker = attacker; Target = target; Flags = flags; DeathType = deathType;
        Health = health; Armor = armor; Potential = potential;
        Position = target.Origin; Seq = seq; Index = index;
    }
}

/// <summary>
/// The Damage Text mutator (server producer) — port of the SVQC half of
/// common/mutators/mutator/damagetext/sv_damagetext.qc. On every damage tick it builds a floating-number
/// event (the actual health/armor removed + the pre-split potential damage), computes the wire flags, folds
/// same-frame repeated hits (shotgun pellets) onto the previous event, and queues it for the client
/// <c>DamageTextLayer</c>. Gated by <c>sv_damagetext</c> (xonotic-server.cfg default <b>2</b>; 0 disables).
///
/// Ported faithfully (the PlayerDamaged handler): the skips (sv_damagetext &lt;= 0; hit == attacker;
/// potential_damage == 0; instagib-vaporizer one-shot suppression), the same-frame accumulation onto the
/// previous event (when the SAME attacker+target+deathtype hit again this frame), the flag computation
/// (SAMETEAM / BIG_HEALTH|ARMOR|POTENTIAL at DAMAGETEXT_SHORT_LIMIT / NO_ARMOR when armor==0 / NO_POTENTIAL
/// when armor+health ≈ potential within 5 / STOP_ACCUMULATION on the first hit from an attacker after
/// respawn via the dent_attackers set), and the per-spawn / disconnect bitset clear. The wire encoding (the
/// PRECISION_MULTIPLIER fixed-point + int24/short selection) lives in the client layer; the server passes the
/// un-multiplied amounts in <see cref="DamageTextEvent"/>.
///
/// Visibility tiers (parity §11): QC's <c>write_damagetext</c> filters PER VIEWER by sv_damagetext
/// 1/2/3 (spectators+observers / +attacker / all). The queue itself is unfiltered (every hit, like the
/// linked temp entities); the server applies <see cref="ShouldShowTo"/> per event and player when it sends
/// them — without it a player sees a number for EVERY bot-vs-bot hit on the map, with off-screen
/// ones pinned near the crosshair by the 2D out-of-view fallback.
///
/// ClientDisconnect dent_attackers clear (sv_damagetext.qc:138-148): QC's
/// MUTATOR_HOOKFUNCTION(damagetext, ClientDisconnect) walks every player and clears the leaving
/// client's bit from their <c>dent_attackers</c> set, so a freed/reused edict slot can't mis-fire the
/// STOP_ACCUMULATION first-hit gate. This port subscribes <see cref="MutatorHooks.ClientDisconnect"/>
/// (fired from ClientManager.ClientDisconnect after the leaver is declassified) and removes the leaver from
/// every remaining live player's
/// <c>DentAttackers</c> set — the C# successor to QC's <c>FOREACH_CLIENT(true, dent_attackers[…] &amp;= ~BIT)</c>.
/// </summary>
[Mutator]
public sealed class DamagetextMutator : MutatorBase
{
    public DamagetextMutator() => NetName = "damagetext";

    // QC: REGISTER_MUTATOR(damagetext, true) — always registered; the PlayerDamaged handler early-outs when
    // sv_damagetext <= 0. Modeling IsEnabled on the cvar is equivalent (the handler is the only behavior).
    public override bool IsEnabled =>
        Api.Services is not null && Api.Cvars.GetFloat("sv_damagetext") > 0f;

    private HookHandler<MutatorHooks.PlayerDamagedArgs>? _onDamaged;
    private HookHandler<MutatorHooks.PlayerSpawnArgs>? _onSpawn;
    private HookHandler<MutatorHooks.ClientDisconnectArgs>? _onDisconnect;

    public override void Hook()
    {
        _onDamaged ??= OnPlayerDamaged;
        _onSpawn ??= OnPlayerSpawn;
        _onDisconnect ??= OnClientDisconnect;
        MutatorHooks.PlayerDamaged.Add(_onDamaged);
        MutatorHooks.PlayerSpawn.Add(_onSpawn);
        MutatorHooks.ClientDisconnect.Add(_onDisconnect);
    }

    public override void Unhook()
    {
        if (_onDamaged is not null) MutatorHooks.PlayerDamaged.Remove(_onDamaged);
        if (_onSpawn is not null) MutatorHooks.PlayerSpawn.Remove(_onSpawn);
        if (_onDisconnect is not null) MutatorHooks.ClientDisconnect.Remove(_onDisconnect);
        ClearWorldState();
    }

    /// <summary>Clear queued damage-text events and same-frame accumulation entity references on teardown.</summary>
    public void ClearWorldState()
    {
        lock (_pendingLock)
        {
            _pending.Clear();
            ResetPrevLocked();
        }
    }

    /// <summary>Clear static-registry damagetext pending queue and entity refs after <c>GameWorld.Shutdown()</c>.</summary>
    public static void ResetStaticState()
        => (Mutators.ByName("damagetext") as DamagetextMutator)?.ClearWorldState();

    // The queued events for the client to draw, plus the QC same-frame accumulation state (static entity
    // net_text_prev / static float net_damagetext_prev_time). _prev points at the last queued event's index.
    private readonly object _pendingLock = new();
    private readonly List<DamageTextEvent> _pending = new();
    private float _prevTime = float.NegativeInfinity;
    private int? _prev; // index into _pending of the event to accumulate onto this frame
    private Entity? _prevAttacker, _prevTarget;
    private string _prevDeathType = "";
    private uint _prevSeq;
    private int _prevIndex;

    private void ResetPrevLocked()
    {
        _prev = null;
        _prevTime = float.NegativeInfinity;
        _prevAttacker = null;
        _prevTarget = null;
        _prevDeathType = "";
    }

    /// <summary>
    /// Port of the per-viewer visibility gate in QC <c>write_damagetext</c> (sv_damagetext.qc:32-37): may this
    /// viewer see a number for a hit credited to a given attacker? Tier &gt;= 3 shows every hit; tier &gt;= 2
    /// (the shipped default) shows the viewer their OWN hits; tier &gt;= 1 shows a spectator their spectatee's
    /// hits and a free-fly OBSERVER everything. Tier &lt;= 0 never queues (the producer early-outs).
    /// </summary>
    public static bool ShouldShowTo(float tier, bool viewerIsAttacker, bool viewerIsObserver,
        bool viewerSpectatesAttacker = false)
        => tier >= 3f
        || (tier >= 2f && viewerIsAttacker)
        || (tier >= 1f && (viewerIsObserver || viewerSpectatesAttacker));

    /// <summary>
    /// Take the queued events. The server does so every tick and sends each to the players who may see it
    /// (<see cref="ShouldShowTo"/>), whose <c>DamageTextLayer</c> draws them. Empties the queue.
    /// </summary>
    public IReadOnlyList<DamageTextEvent> DrainPending()
    {
        lock (_pendingLock)
        {
            if (_pending.Count == 0)
            {
                ResetPrevLocked();
                return System.Array.Empty<DamageTextEvent>();
            }
            var copy = _pending.ToArray();
            _pending.Clear();
            // The accumulation pointer is per-frame; drop it so the next frame (or a subsequent hit after a
            // mid-tick drain) starts a fresh group without indexing an emptied list.
            ResetPrevLocked();
            return copy;
        }
    }

    // MUTATOR_HOOKFUNCTION(damagetext, PlayerDamaged)
    private bool OnPlayerDamaged(ref MutatorHooks.PlayerDamagedArgs args)
    {
        if (Api.Services is null) return false;
        if (Api.Cvars.GetFloat("sv_damagetext") <= 0f) return false;

        Entity? attacker = args.Attacker;
        Entity hit = args.Target;
        if (attacker is not null && ReferenceEquals(hit, attacker)) return false; // hit == attacker
        float health = args.Health;
        float armor = args.Armor;
        string deathType = args.DeathType;
        float potential = args.PotentialDamage;
        if (potential == 0f) return false;

        // QC: instagib + DEATH_WEAPONOF == WEP_VAPORIZER → suppress (the one-shot kill text).
        if (Mutators.ByName("instagib") is { IsEnabled: true }
            && Damage.DeathTypes.WeaponNetNameOf(deathType) == "vaporizer")
            return false;

        float time = Api.Clock.Time;
        bool ownShot = attacker is not null && ReferenceEquals(WeaponShot.Actor, attacker);
        uint seq = ownShot ? WeaponShot.Seq : 0;
        int index = ownShot ? WeaponShot.Index : 0;
        bool sameTeam = attacker is not null && Teams.SameTeam(hit, attacker);

        lock (_pendingLock)
        {
            // QC same-frame accumulation: if the SAME attacker+hit+deathtype already produced an event THIS frame,
            // add this damage onto it (shotgun pellets / multi-hit accumulate into one number).
            bool multiple = _prevTime == time && _prev is int prevIdx
                && prevIdx >= 0 && prevIdx < _pending.Count
                && ReferenceEquals(_prevAttacker, attacker) && ReferenceEquals(_prevTarget, hit)
                && _prevDeathType == deathType && _prevSeq == seq && _prevIndex == index; // one number per shot, for the shooter's client

            if (multiple)
            {
                DamageTextEvent p = _pending[_prev!.Value];
                health += p.Health;
                armor += p.Armor;
                potential += p.Potential;
            }

            int flags = 0;
            if (sameTeam) flags |= DamageTextWire.FlagSameTeam;
            if (health >= DamageTextWire.ShortLimit) flags |= DamageTextWire.FlagBigHealth;
            if (armor >= DamageTextWire.ShortLimit) flags |= DamageTextWire.FlagBigArmor;
            if (potential >= DamageTextWire.ShortLimit) flags |= DamageTextWire.FlagBigPotential;
            if (armor == 0f) flags |= DamageTextWire.FlagNoArmor;
            if (AlmostEqualsEps(armor + health, potential, 5f)) flags |= DamageTextWire.FlagNoPotential;

            if (multiple)
            {
                // Update the previous event in place (QC rewrites net_text_prev's fields and returns).
                _pending[_prev!.Value] = new DamageTextEvent(attacker!, hit, flags, deathType, health, armor, potential, seq, index);
                return false;
            }

            // First hit from this attacker since the target last respawned → force a fresh client accumulation group.
            if (attacker is not null && hit.DentAttackers.Add(attacker))
                flags |= DamageTextWire.FlagStopAccumulation;

            var ev = new DamageTextEvent(attacker ?? hit, hit, flags, deathType, health, armor, potential, seq, index);
            _pending.Add(ev);

            _prev = _pending.Count - 1;
            _prevTime = time;
            _prevAttacker = attacker;
            _prevTarget = hit;
            _prevDeathType = deathType;
            _prevSeq = seq;
            _prevIndex = index;
        }
        return false;
    }

    // MUTATOR_HOOKFUNCTION(damagetext, PlayerSpawn) — clear the per-victim first-hit bitset.
    private bool OnPlayerSpawn(ref MutatorHooks.PlayerSpawnArgs args)
    {
        args.Player.DentAttackers.Clear();
        return false;
    }

    // MUTATOR_HOOKFUNCTION(damagetext, ClientDisconnect) — QC FOREACH_CLIENT(true, dent_attackers[etof(leaver)-1
    // bit] &= ~BIT): drop the leaving client from every player's first-hit set so a freed/reused slot can't
    // mis-fire STOP_ACCUMULATION. Keyed on the live Entity ref here, so we remove the leaver object from each set.
    private bool OnClientDisconnect(ref MutatorHooks.ClientDisconnectArgs args)
    {
        if (Api.Services is null) return false;
        Entity leaver = args.Player;
        foreach (Entity it in Api.Entities.FindByClass("player"))
        {
            if (it.IsFreed || (it.Flags & EntFlags.Client) == 0) continue;
            it.DentAttackers.Remove(leaver);
        }
        return false;
    }

    /// <summary>QC almost_equals_eps(a, b, eps): |a - b| &lt; eps (the NO_POTENTIAL test).</summary>
    private static bool AlmostEqualsEps(float a, float b, float eps) => MathF.Abs(a - b) < eps;
}
