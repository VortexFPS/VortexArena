using System;
using System.Numerics;

namespace VortexArena.Engine.Particles;

// =====================================================================================================
//  Particles tied to a gun. This is an addition to the port of cl_particles.c: DarkPlaces spawns every
//  particle into the world and forgets where it came from. A spawn that names no carrier takes none of the
//  paths in this file and draws no random number for it, so the ported behaviour is untouched.
//
//  A carrier is a muzzle: a position, a direction and a velocity that the host supplies once a frame. A tied
//  particle goes through two states.
//    held      it moves with the carrier. Flashes and sparks turn with it as well.
//    let go    it keeps the velocity the carrier had, which air drag then takes away, on top of the motion
//              its effect gives it.
// =====================================================================================================

/// <summary>Where one gun's muzzle is this frame (Quake units and axes).</summary>
public struct ParticleCarrier
{
    /// <summary>Which gun this slot stands for; another number means another gun. 0 marks an unused slot.</summary>
    public int Serial;
    public Vector3 Origin, Forward, Left, Up;
    public Vector3 Velocity;
}

/// <summary>What a tied spawn takes from its carrier.</summary>
public enum ParticleTieMode : byte
{
    None,
    /// <summary>A burst at the muzzle. Flash and sparks stay locked to it, smoke leaves it over a short time.</summary>
    Muzzle,
    /// <summary>A piece of a projectile's trail near the gun. It follows the muzzle by a share of its movement
    /// that shrinks with the distance flown.</summary>
    Trail,
}

/// <summary>Ties one spawn to a carrier. The default value ties nothing.</summary>
public readonly record struct ParticleTie
{
    public ParticleTieMode Mode { get; init; }
    public int Carrier { get; init; }
    public int Serial { get; init; }

    /// <summary>Seconds over which the smoke of a burst leaves the muzzle.</summary>
    public float Emit { get; init; }
    /// <summary>Seconds a flash, spark or trail particle stays with the muzzle.</summary>
    public float Hold { get; init; }
    /// <summary>Share of the carrier's velocity a particle keeps when it is let go.</summary>
    public float Inherit { get; init; }
    /// <summary>How fast air drag takes that velocity away, per second.</summary>
    public float Drag { get; init; }

    /// <summary><see cref="ParticleTieMode.Trail"/>: the share of the muzzle's movement followed at the start and
    /// at the end of the segment.</summary>
    public float StartWeight { get; init; }
    public float EndWeight { get; init; }
    /// <summary><see cref="ParticleTieMode.Trail"/>: where the muzzle was when the segment was laid out.</summary>
    public Vector3 Reference { get; init; }
}

public sealed partial class ParticleSim
{
    private struct Tie
    {
        public int Position;        // of this particle in _tied; a slot reused since then holds another number
        public int Carrier, Serial;
        public bool Released, Turns;
        public float HeldUntil, Weight, Inherit, Drag;
        public Vector3 Carry;
    }

    /// <summary>Carried velocity below this (units per second) is dropped and the particle is an ordinary one again.</summary>
    private const float CarryDone = 1f;

    private Tie[] _ties = [];           // by pool slot
    private int[] _tied = [];           // the slots with a tie, in the order they were tied
    private int _tiedCount;
    private ParticleCarrier[] _carriers = [];
    private float _carrierTime;         // of the frame being worked on; the simulation's clock is one behind until its update

    /// <summary>Particles that are held by a carrier or still have velocity from one.</summary>
    public int TiedCount => _tiedCount;

    /// <summary>
    /// Takes this frame's carriers, moves every tied particle with its own, and lets go of those whose time is up
    /// or whose carrier is gone. Call it before the frame's spawns and <see cref="Update(float)"/>, with the same
    /// <paramref name="time"/> as that update.
    /// </summary>
    public void MoveCarriers(ReadOnlySpan<ParticleCarrier> carriers, float time)
    {
        float frametime = Math.Clamp(time - _updateTime, 0f, 1f);
        int kept = 0;
        for (int i = 0; i < _tiedCount; i++)
        {
            int slot = _tied[i];
            ref Particle p = ref _pool[slot];
            if (!p.Active || !p.Tied || _ties[slot].Position != i) continue;
            ref Tie tie = ref _ties[slot];

            if (!tie.Released)
            {
                ref readonly ParticleCarrier from = ref _carriers[tie.Carrier];
                bool present = tie.Carrier < carriers.Length && carriers[tie.Carrier].Serial == tie.Serial;
                if (present) Follow(ref p, tie, from, carriers[tie.Carrier]);
                if (!present || time >= tie.HeldUntil)
                {
                    tie.Released = true;
                    tie.Carry = (present ? carriers[tie.Carrier].Velocity : from.Velocity) * (tie.Inherit * tie.Weight);
                }
            }
            else if (frametime > 0f)
            {
                Vector3 step;
                if (tie.Drag > 0f)
                {
                    float keep = MathF.Exp(-tie.Drag * frametime);
                    step = tie.Carry * ((1f - keep) / tie.Drag);
                    tie.Carry *= keep;
                }
                else step = tie.Carry * frametime;
                p.Org += step;
            }

            if (tie.Released && tie.Carry.LengthSquared() < CarryDone * CarryDone)
            {
                p.Tied = false;
                continue;
            }
            tie.Position = kept;
            _tied[kept++] = slot;
        }
        _tiedCount = kept;

        if (_carriers.Length < carriers.Length) Array.Resize(ref _carriers, carriers.Length);
        carriers.CopyTo(_carriers);
        Array.Clear(_carriers, carriers.Length, _carriers.Length - carriers.Length);
        _carrierTime = time;
    }

    private static void Follow(ref Particle p, in Tie tie, in ParticleCarrier from, in ParticleCarrier to)
    {
        if (!tie.Turns)
        {
            Vector3 moved = (to.Origin - from.Origin) * tie.Weight;
            p.Org += moved;
            p.SortOrg += moved;
            p.LastTraced += moved;
            return;
        }
        p.Org = to.Origin + Turn(p.Org - from.Origin, from, to);
        p.SortOrg = to.Origin + Turn(p.SortOrg - from.Origin, from, to);
        p.LastTraced = to.Origin + Turn(p.LastTraced - from.Origin, from, to);
        p.Vel = Turn(p.Vel, from, to);
    }

    private static Vector3 Turn(Vector3 v, in ParticleCarrier from, in ParticleCarrier to) =>
        to.Forward * Vector3.Dot(v, from.Forward) + to.Left * Vector3.Dot(v, from.Left) + to.Up * Vector3.Dot(v, from.Up);

    private bool TryCarrier(in ParticleTie tie, out ParticleCarrier carrier)
    {
        carrier = default;
        if (tie.Mode == ParticleTieMode.None || (uint)tie.Carrier >= (uint)_carriers.Length) return false;
        carrier = _carriers[tie.Carrier];
        return carrier.Serial != 0 && carrier.Serial == tie.Serial;
    }

    /// <summary>
    /// Whether a block of a muzzle effect is smoke, which leaves the gun, rather than flash, glow or sparks, which
    /// stay on it. Smoke is a sprite that lasts, and that either grows or uses one of the particle font's eight
    /// smoke pictures.
    /// </summary>
    internal static bool IsMuzzleSmoke(ParticleEmitterInfo info)
    {
        if (info.Type == ParticleType.Spark || info.Orientation == ParticleOrientation.Spark) return false;
        float visible = info.AlphaFade > 0f ? info.AlphaMax / info.AlphaFade : float.MaxValue;
        if (info.TimeMax > 0f) visible = MathF.Min(visible, info.TimeMax);
        return visible > 0.2f && (info.SizeIncrease > 0f || info.Tex0 < 8);
    }

    /// <summary>Ties a burst's particle, the <paramref name="number"/>th of its block, to the muzzle.</summary>
    private void TieToMuzzle(int slot, in ParticleTie tie, bool smoke, int number)
    {
        ref Particle p = ref _pool[slot];
        float held = tie.Hold;
        if (smoke)
        {
            // Spread evenly over the time without drawing a random number: the golden ratio's multiples.
            float wait = tie.Emit * (number * 0.618034f % 1f);
            p.DelayedSpawn = _carrierTime + wait;
            p.Die += wait;
            held = wait;
        }
        AddTie(slot, tie, weight: 1f, turns: true, _carrierTime + held);
    }

    /// <summary>Ties a trail particle <paramref name="along"/> (0 to 1) its segment to the muzzle.</summary>
    private void TieToTrail(int slot, in ParticleTie tie, in ParticleCarrier carrier, float along)
    {
        float weight = tie.StartWeight + (tie.EndWeight - tie.StartWeight) * Math.Clamp(along, 0f, 1f);
        if (weight <= 0f) return;
        ref Particle p = ref _pool[slot];
        Vector3 moved = (carrier.Origin - tie.Reference) * weight;
        p.Org += moved;
        p.SortOrg += moved;
        p.LastTraced += moved;
        AddTie(slot, tie, weight, turns: false, _carrierTime + tie.Hold);
    }

    private void AddTie(int slot, in ParticleTie tie, float weight, bool turns, float heldUntil)
    {
        if (_ties.Length < _pool.Length) Array.Resize(ref _ties, _pool.Length);
        if (_tiedCount == _tied.Length) Array.Resize(ref _tied, Math.Max(256, _tied.Length * 2));
        _ties[slot] = new Tie
        {
            Position = _tiedCount, Carrier = tie.Carrier, Serial = tie.Serial, Turns = turns,
            HeldUntil = heldUntil, Weight = weight, Inherit = tie.Inherit, Drag = tie.Drag,
        };
        _tied[_tiedCount++] = slot;
        _pool[slot].Tied = true;
    }
}
