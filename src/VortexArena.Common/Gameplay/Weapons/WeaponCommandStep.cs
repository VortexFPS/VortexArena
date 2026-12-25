using VortexArena.Common.Framework;
using VortexArena.Common.Physics;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// One weapon step for one input command. The server runs it for every command it processes and the client runs
/// it for every command it issues, in this order, so the two agree about ammo, refire and the weapon in hand:
/// <list type="number">
///   <item><see cref="Begin"/> moves the player's weapon clock on by the command's length;</item>
///   <item>the caller applies the command's impulse (weapon switch, reload), which may schedule against that clock;</item>
///   <item><see cref="Run"/> runs the switching and firing state machine and the Vortex charge around it.</item>
/// </list>
/// Weapons without <see cref="Weapon.SupportsPrediction"/> switch here like the rest but do their firing once
/// per server tick, through <see cref="RunTick"/>.
/// </summary>
public static class WeaponCommandStep
{
    /// <summary>
    /// Start <paramref name="player"/>'s weapon step for command <paramref name="seq"/>.
    /// <paramref name="serverTime"/> is the server's clock, or null on a client.
    /// </summary>
    public static void Begin(Entity player, uint seq, float dt, double? serverTime)
    {
        WeaponTime.Advance(player, dt, serverTime);
        player.WeaponCommandSeq = seq;
        WeaponShot.Begin(player, seq);
    }

    /// <summary>Run the weapons for the command <see cref="Begin"/> started, then close it.</summary>
    public static void Run(Entity player, IMovementInput command)
    {
        var slot = new WeaponSlot(0);
        float dt = player.WeaponFrameDt;
        Vortex? vortex = Weapons.ByName("vortex") as Vortex;
        // QC PlayerThink: with charge_always the held Vortex charges before the weapon frame.
        if (vortex is not null && player.ActiveWeaponId == vortex.RegistryId)
            vortex.ChargeAlwaysRegen(player, slot, dt);

        // A command that is run again after a correction must not swing twice.
        if (PredictionContext.Current is not { Silent: true })
            player.WeaponState(slot).Swing?.Step(dt);

        WeaponFireDriver.FrameForCommand(player, command);

        // QC PlayerThink's second slot loop: the charge falls back toward its limit after the weapon frame.
        // "Held" is asked before the weapon frame in Base's caller; the weapon frame can only change the answer
        // by finishing a switch, one command early or late.
        vortex?.RotCharge(player, slot, player.ActiveWeaponId == vortex.RegistryId, dt);
        player.WeaponCommandSeq = 0;
        WeaponShot.End();
    }

    /// <summary>
    /// The once-per-tick half for a player whose weapons follow the weapon clock: the offhand button, and the
    /// firing of a weapon that cannot run per command yet. <paramref name="input"/> is the tick's combined input.
    /// </summary>
    public static void RunTick(Entity player, IMovementInput? input)
    {
        if (player.GetResource(ResourceType.Health) < 1f)
            return;
        WeaponFireDriver.PublishOffhand(player, input);
        player.WeaponFrameDt = WeaponFireDriver.WeaponFrameTime();
        WeaponFireDriver.TickUnpredicted(player, input);
    }
}
