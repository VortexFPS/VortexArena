using System;
using VortexArena.Common.Diagnostics;
using VortexArena.Engine.Particles;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>Where a drawn gun's muzzle is in this frame (Quake units and axes).</summary>
public struct MuzzlePose
{
    public NVec3 Origin, Forward, Left, Up;
    /// <summary>The velocity of the player who holds the gun.</summary>
    public NVec3 Velocity;
    /// <summary>Where spent shells leave the gun.</summary>
    public NVec3 Eject;
    /// <summary>Which gun this is. Another number ends everything tied to the muzzle, as its place then jumps.</summary>
    public int Gun;
}

/// <summary>A tie to one gun's muzzle, for as long as that gun is drawn. The default value is no tie.</summary>
public readonly record struct MuzzleHandle(int Slot, int Serial)
{
    public bool IsNone => Serial == 0;
}

/// <summary>
/// The muzzles that weapon effects are tied to. A gun gets a place here with its first shot, is asked once a frame
/// where its muzzle is drawn, and loses its place a moment after its last shot. Flashes, smoke, beams, trails and
/// shells take their start from here, so they stay on the gun while the player moves, turns, bobs and recoils.
/// </summary>
public sealed class MuzzleAnchors
{
    /// <summary>The shooter number of the gun in the local player's hands. Other guns go by their player's net id.</summary>
    public const int Own = -1;
    public const int Nobody = 0;

    /// <summary>Finds a shooter's muzzle as it is drawn in this frame. False when that gun is not drawn.</summary>
    public delegate bool PoseSource(int shooter, out MuzzlePose pose);

    private const int Capacity = 32;
    private const float KeptFor = 1.5f;        // longer than any effect stays tied
    private const float JumpDistance = 128f;   // a longer step than this, beyond what the speed explains, is a teleport

    private struct Slot
    {
        public int Shooter, Serial;
        public float Idle;
        public MuzzlePose Pose;
    }

    private readonly Slot[] _slots = new Slot[Capacity];
    private readonly ParticleCarrier[] _carriers = new ParticleCarrier[Capacity];
    private int _used;          // slots up to the last one in use
    private int _lastSerial;
    private int _cvarVersion = int.MinValue;
    private bool _attach = true;

    /// <summary>Where the poses come from. Without one, effects stay where they are spawned.</summary>
    public PoseSource? Source { get; set; }

    /// <summary>Whether effects follow their guns (<c>cl_weaponfx_attach</c>).</summary>
    public bool Enabled => Source is not null && _attach;

    /// <summary>Multiplier on the shooter's velocity that smoke and shells take along
    /// (<c>cl_weaponfx_inherit_velocity</c>).</summary>
    public float Inherit { get; private set; } = 1f;

    /// <summary>Seconds for which a projectile's trail stays joined to the muzzle (<c>cl_weaponfx_trail_attach</c>).</summary>
    public float TrailAttach { get; private set; } = 0.1f;

    /// <summary>The muzzles for the particle simulation; a tie's carrier number is the place in this list.</summary>
    public ReadOnlySpan<ParticleCarrier> Carriers => _carriers.AsSpan(0, _used);

    /// <summary>Asks for the drawn muzzles of this frame. Call it once the guns stand where they will be drawn.</summary>
    public void Update(float dt)
    {
        ReadSettings();
        if (_used == 0) return;
        using var scope = Prof.Sample("muzzles");
        int used = 0;
        for (int i = 0; i < _used; i++)
        {
            ref Slot slot = ref _slots[i];
            if (slot.Serial == 0) continue;
            slot.Idle += dt;
            if (!Enabled || slot.Idle > KeptFor || !Source!(slot.Shooter, out MuzzlePose pose)
                || pose.Gun != slot.Pose.Gun || Jumped(slot.Pose, pose, dt))
            {
                slot = default;
                _carriers[i] = default;
                continue;
            }
            Place(i, pose);
            used = i + 1;
        }
        _used = used;
    }

    private static bool Jumped(in MuzzlePose from, in MuzzlePose to, float dt)
    {
        float allowed = JumpDistance + 2f * dt * MathF.Max(from.Velocity.Length(), to.Velocity.Length());
        return NVec3.DistanceSquared(from.Origin, to.Origin) > allowed * allowed;
    }

    /// <summary>A tie to this shooter's muzzle, or none when effects are not tied or the gun is not drawn.</summary>
    public MuzzleHandle Take(int shooter)
    {
        if (shooter == Nobody || !Enabled) return default;
        int free = -1, oldest = 0;
        for (int i = 0; i < Capacity; i++)
        {
            ref Slot slot = ref _slots[i];
            if (slot.Serial == 0)
            {
                if (free < 0) free = i;
                continue;
            }
            if (slot.Shooter == shooter)
            {
                slot.Idle = 0f;
                return new MuzzleHandle(i, slot.Serial);
            }
            if (slot.Idle > _slots[oldest].Idle) oldest = i;
        }
        if (!Source!(shooter, out MuzzlePose pose)) return default;
        int at = free >= 0 ? free : oldest;
        if (++_lastSerial == 0) _lastSerial = 1;
        _slots[at] = new Slot { Shooter = shooter, Serial = _lastSerial };
        Place(at, pose);
        _used = Math.Max(_used, at + 1);
        return new MuzzleHandle(at, _lastSerial);
    }

    private void Place(int i, in MuzzlePose pose)
    {
        _slots[i].Pose = pose;
        _carriers[i] = new ParticleCarrier
        {
            Serial = _slots[i].Serial, Origin = pose.Origin, Velocity = pose.Velocity,
            Forward = pose.Forward, Left = pose.Left, Up = pose.Up,
        };
    }

    /// <summary>Where the muzzle is now. False once the gun is gone, lowered or replaced; the tie never comes back.</summary>
    public bool TryGet(MuzzleHandle handle, out MuzzlePose pose)
    {
        if (handle.IsNone || _slots[handle.Slot].Serial != handle.Serial)
        {
            pose = default;
            return false;
        }
        _slots[handle.Slot].Idle = 0f;
        pose = _slots[handle.Slot].Pose;
        return true;
    }

    /// <summary>Ties the particles of a muzzle flash.</summary>
    internal ParticleTie Burst(MuzzleHandle handle, in MuzzleEffect how) => handle.IsNone ? default : new ParticleTie
    {
        Mode = ParticleTieMode.Muzzle, Carrier = handle.Slot, Serial = handle.Serial,
        Emit = how.Emit, Hold = how.Hold, Inherit = how.Inherit * Inherit, Drag = how.Drag,
    };

    /// <summary>
    /// Ties a piece of a projectile's trail laid out in this frame. The weights are the share of the muzzle's
    /// movement that its two ends follow.
    /// </summary>
    internal ParticleTie Trail(MuzzleHandle handle, float hold, float startWeight, float endWeight) =>
        hold <= 0f || !TryGet(handle, out MuzzlePose pose) ? default : new ParticleTie
        {
            Mode = ParticleTieMode.Trail, Carrier = handle.Slot, Serial = handle.Serial,
            Hold = hold, StartWeight = startWeight, EndWeight = endWeight, Reference = pose.Origin,
        };

    private void ReadSettings()
    {
        var cvars = Menu.MenuState.Cvars;
        int version = cvars.ChangeVersion;
        if (version != 0 && version == _cvarVersion) return;
        _cvarVersion = version;
        _attach = Read("cl_weaponfx_attach", 1f) != 0f;
        Inherit = Math.Clamp(Read("cl_weaponfx_inherit_velocity", 1f), 0f, 4f);
        TrailAttach = Math.Clamp(Read("cl_weaponfx_trail_attach", 0.1f), 0f, 1f);

        float Read(string name, float unset)
        {
            float value = cvars.Has(name) ? cvars.GetFloat(name) : unset;
            return float.IsFinite(value) ? value : unset;
        }
    }
}
