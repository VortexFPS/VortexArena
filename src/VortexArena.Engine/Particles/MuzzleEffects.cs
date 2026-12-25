using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;

namespace VortexArena.Engine.Particles;

/// <summary>What a weapon effect has to do with the gun that made it.</summary>
public enum MuzzleEffectKind : byte
{
    /// <summary>Nothing: an impact, an explosion, or not a weapon's at all.</summary>
    None,
    /// <summary>Flash, sparks and smoke at the muzzle.</summary>
    Flash,
    /// <summary>A line that starts at the muzzle and then stays where it is: tracers and rail beams.</summary>
    Tracer,
    /// <summary>A line that stays joined to the muzzle for as long as it is drawn: the Arc's beam.</summary>
    Beam,
    /// <summary>A spent shell, which leaves the gun by its ejection port.</summary>
    Casing,
}

/// <summary>How one weapon effect follows its gun. The times are in seconds.</summary>
/// <param name="Emit">How long the smoke of a flash keeps leaving the muzzle.</param>
/// <param name="Hold">How long flash and sparks at most stay on the muzzle.</param>
/// <param name="Inherit">Share of the shooter's velocity that smoke and shells start with.</param>
/// <param name="Drag">How fast the air takes that velocity away, per second.</param>
public readonly record struct MuzzleEffect(MuzzleEffectKind Kind, float Emit = 0.1f, float Hold = 0.25f,
    float Inherit = 1f, float Drag = 4f);

/// <summary>
/// Which effects belong to a gun's muzzle, and how. These values are the port's own, kept apart from
/// <c>effectinfo.txt</c>, whose effects have no notion of the gun that made them.
/// </summary>
public static class MuzzleEffects
{
    private static readonly MuzzleEffect Tracer = new(MuzzleEffectKind.Tracer);
    private static readonly MuzzleEffect Beam = new(MuzzleEffectKind.Beam);
    private static readonly MuzzleEffect Casing = new(MuzzleEffectKind.Casing);

    // The heavier a gun's smoke, the longer it streams out and the slower it stops.
    private static readonly Dictionary<string, MuzzleEffect> Table = new(StringComparer.Ordinal)
    {
        ["BLASTER_MUZZLEFLASH"] = Flash(emit: 0.06f, drag: 5f),
        ["SHOTGUN_MUZZLEFLASH"] = Flash(emit: 0.12f, drag: 3f),
        ["MACHINEGUN_MUZZLEFLASH"] = Flash(emit: 0.05f, drag: 5f),
        [WeaponFlash.HeavyMachinegunEffect] = Flash(emit: 0.05f, drag: 5f),
        ["RIFLE_MUZZLEFLASH"] = Flash(emit: 0.12f, drag: 3f),
        ["GRENADE_MUZZLEFLASH"] = Flash(emit: 0.14f, drag: 3f),
        ["ROCKET_MUZZLEFLASH"] = Flash(emit: 0.2f, drag: 2.5f),
        ["HAGAR_MUZZLEFLASH"] = Flash(emit: 0.08f, drag: 4f),
        ["SEEKER_MUZZLEFLASH"] = Flash(emit: 0.08f, drag: 4f),
        ["ELECTRO_MUZZLEFLASH"] = Flash(emit: 0.08f, drag: 4f),
        ["ARC_MUZZLEFLASH"] = Flash(emit: 0.08f, drag: 4f),
        ["CRYLINK_MUZZLEFLASH"] = Flash(emit: 0.08f, drag: 4f),
        ["VORTEX_MUZZLEFLASH"] = Flash(emit: 0.12f, drag: 4f),
        ["GREEN_HLAC_MUZZLEFLASH"] = Flash(emit: 0.05f, drag: 5f),
        ["HOOK_MUZZLEFLASH"] = Flash(emit: 0.08f, drag: 4f),
        ["FIREBALL_MUZZLEFLASH"] = Flash(emit: 0.14f, drag: 3f),

        ["BULLET"] = Tracer,
        ["BULLET_WEAK"] = Tracer,
        ["RIFLE"] = Tracer,
        ["RIFLE_WEAK"] = Tracer,
        ["VORTEX_BEAM"] = Tracer,
        ["VAPORIZER_BEAM"] = Tracer,
        ["VAPORIZER_BEAM_HIT"] = Tracer,

        ["ARC_BEAM_LINE"] = Beam,
        ["ARC_BEAM_LINE_HEAL"] = Beam,
        ["ARC_BEAM_LINE_BURST"] = Beam,

        ["CASING_BULLET"] = Casing,
        ["CASING_SHELL"] = Casing,
    };

    private static MuzzleEffect Flash(float emit, float drag) => new(MuzzleEffectKind.Flash, Emit: emit, Drag: drag);

    /// <summary>How the effect with this registry name (<c>EFFECT_*</c> without the prefix) follows its gun.</summary>
    public static MuzzleEffect For(string name) => Table.GetValueOrDefault(name);

    /// <summary>Every effect that belongs to a gun.</summary>
    public static IReadOnlyCollection<string> Names => Table.Keys;
}
