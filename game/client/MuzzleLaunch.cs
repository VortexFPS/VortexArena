using VortexArena.Engine.Particles;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// How a projectile leaves the gun that fired it. It appears at the drawn muzzle and eases onto the path it really
/// flies, and the near end of its trail stays joined to the muzzle for a moment.
/// </summary>
internal struct MuzzleLaunch
{
    private const float EaseTime = 0.15f;

    // A projectile that is further ahead of the muzzle than this, or further beside its line, was not just fired.
    private const float LongestLead = 48f, LeadTime = 0.1f, WidestMiss = 64f;

    private int _shooter;
    private bool _started;
    private MuzzleHandle _gun;
    private NVec3 _offset;    // from its path to the muzzle, as it was fired
    private NVec3 _muzzle;    // where the muzzle was in the last frame

    /// <param name="shooter">Whose gun fired it, as <see cref="MuzzleAnchors"/> counts them.</param>
    public MuzzleLaunch(int shooter) => _shooter = shooter;

    /// <summary>Seconds since it was first drawn.</summary>
    public float Age { get; private set; }

    /// <summary>Whether it still has anything to do with its gun.</summary>
    public readonly bool IsActive => _shooter != MuzzleAnchors.Nobody;

    /// <summary>From here on it is drawn where it flies.</summary>
    public void LetGo()
    {
        _shooter = MuzzleAnchors.Nobody;
        _gun = default;
    }

    /// <summary>One drawn frame. Moves <paramref name="position"/> from where the projectile flies to where it is
    /// drawn, and the end of the trail so far along with the muzzle.</summary>
    public void Advance(MuzzleAnchors? guns, ref NVec3 position, NVec3 velocity, ref NVec3 trailEnd, float dt, bool anchorAtLaunch)
    {
        if (guns is null)
        {
            LetGo();
            return;
        }
        if (!_started)
        {
            _started = true;
            if (!WasJustFired(guns, position, velocity))
                LetGo();
            else if (anchorAtLaunch)
            {
                // Plasma marks where the shot went. Join the first segment to the barrel once, then
                // leave the bolt on its simulated path and all emitted particles in world space.
                trailEnd = _muzzle;
                LetGo();
            }
            else
                position = trailEnd = _muzzle;
            return;
        }
        float follows = Weight(guns, Age);
        Age += dt;
        if (follows > 0f && guns.TryGet(_gun, out MuzzlePose pose))
        {
            trailEnd += (pose.Origin - _muzzle) * follows;
            _muzzle = pose.Origin;
        }
        float t = Age / EaseTime;
        if (t < 1f) position += _offset * (1f - t * t * (3f - 2f * t));
        else if (Age >= guns.TrailAttach) LetGo();
    }

    private bool WasJustFired(MuzzleAnchors guns, NVec3 position, NVec3 velocity)
    {
        _gun = guns.Take(_shooter);
        if (!guns.TryGet(_gun, out MuzzlePose pose)) return false;
        float speed = velocity.Length();
        NVec3 line = speed > 1f ? velocity / speed : pose.Forward;
        NVec3 lead = position - pose.Origin;
        float ahead = NVec3.Dot(lead, line);
        if (ahead < -LongestLead || ahead > LongestLead + LeadTime * speed
            || (lead - line * ahead).LengthSquared() > WidestMiss * WidestMiss)
            return false;
        _muzzle = pose.Origin;
        _offset = -lead;
        return true;
    }

    /// <summary>Joins the piece of trail from the one drawn at <paramref name="fromAge"/> to now to the muzzle.</summary>
    /// <param name="ended">The piece ends where the projectile did, which does not move.</param>
    public readonly ParticleTie Tie(MuzzleAnchors? guns, float fromAge, bool ended = false)
        => _gun.IsNone || guns is null ? default
            : guns.Trail(_gun, guns.TrailAttach - Age, Weight(guns, fromAge), ended ? 0f : Weight(guns, Age));

    private static float Weight(MuzzleAnchors guns, float age)
        => age < guns.TrailAttach ? 1f - age / guns.TrailAttach : 0f;
}
