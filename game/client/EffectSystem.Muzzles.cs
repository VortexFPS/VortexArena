using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Engine.Particles;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// Effects that belong to a gun. They arrive before this frame's guns are in place, so they wait for
/// <see cref="FlushMuzzleSpawns"/> and then start at the muzzle as it is about to be drawn.
/// </summary>
public partial class EffectSystem
{
    private readonly record struct MuzzleSpawn(int Shooter, string Name, NVec3 Origin, NVec3 Velocity, float Count,
        Color? Tint, ArcPath? Path);

    private readonly List<MuzzleSpawn> _muzzleSpawns = new(32);
    private MuzzleAnchors? _muzzles;

    /// <summary>The guns that effects can follow. Null where nobody draws any: effects then stay where they start.</summary>
    internal MuzzleAnchors? Muzzles
    {
        get => _muzzles;
        set
        {
            _muzzles = value;
            if (WeaponsFx is not null) WeaponsFx.Muzzles = value;
            if (FaithfulParticles is not null) FaithfulParticles.Muzzles = value;
        }
    }

    /// <summary>
    /// <see cref="Spawn(string, NVec3, NVec3, float, Color?, ArcPath?, MuzzleHandle)"/> for an effect that
    /// <paramref name="shooter"/>'s gun makes (<see cref="MuzzleAnchors.Own"/>, or a player's net id).
    /// </summary>
    public void SpawnAtMuzzle(int shooter, string name, NVec3 origin, NVec3 velocity, float count, Color? tint = null,
        ArcPath? path = null)
    {
        if (shooter == MuzzleAnchors.Nobody || Muzzles is not { Enabled: true }
            || MuzzleEffects.For(name).Kind == MuzzleEffectKind.None)
            Spawn(name, origin, velocity, count, tint, path);
        else
            _muzzleSpawns.Add(new MuzzleSpawn(shooter, name, origin, velocity, count, tint, path));
    }

    /// <summary>Makes the effects that waited for their guns.</summary>
    internal void FlushMuzzleSpawns()
    {
        for (int i = 0; i < _muzzleSpawns.Count; i++)
        {
            MuzzleSpawn s = _muzzleSpawns[i];
            MuzzleHandle gun = Muzzles?.Take(s.Shooter) ?? default;
            NVec3 origin = s.Origin, velocity = s.Velocity;
            if (!gun.IsNone && Muzzles!.TryGet(gun, out MuzzlePose pose))
                switch (MuzzleEffects.For(s.Name).Kind)
                {
                    case MuzzleEffectKind.Flash:
                        origin = pose.Origin;
                        velocity = pose.Forward * s.Velocity.Length();
                        break;
                    case MuzzleEffectKind.Tracer:
                        // The velocity is the far end. With the gun right against a wall that lies behind the drawn
                        // muzzle, and the line would point back at the player.
                        if (NVec3.Dot(velocity - pose.Origin, velocity - origin) > 0f) origin = pose.Origin;
                        break;
                    case MuzzleEffectKind.Casing:
                        origin = pose.Eject;
                        velocity += pose.Velocity * Muzzles.Inherit;
                        break;
                }
            Spawn(s.Name, origin, velocity, s.Count, s.Tint, s.Path, gun);
        }
        _muzzleSpawns.Clear();
    }

    /// <summary>The tie for the particles of an effect made at a muzzle.</summary>
    private ParticleTie ParticleTieFor(string name, MuzzleHandle gun)
    {
        if (gun.IsNone || Muzzles is null) return default;
        MuzzleEffect how = MuzzleEffects.For(name);
        return how.Kind == MuzzleEffectKind.Flash ? Muzzles.Burst(gun, how) : default;
    }
}
