using System.Numerics;
using VortexArena.Common.Framework;

namespace VortexArena.Common.Gameplay;

/// <summary>
/// Moves one projectile by one server tick with the server's own physics, for a client that flies its own copy
/// (planning/specs/predicted-weapons.md, section 6). The physics live in VortexArena.Engine, which the netcode
/// does not reference.
/// </summary>
public interface IProjectileStepper
{
    /// <summary>
    /// Run a whole tick: what the projectile does by itself, then its movement with everything it touches. The
    /// projectile may be gone afterwards.
    /// </summary>
    /// <param name="projectile">The projectile, in the entity table of the predicted world.</param>
    /// <param name="time">The time at the start of the tick, on the projectile's own clock.</param>
    /// <param name="length">The length of a server tick in seconds.</param>
    /// <returns>What the projectile itself did to its velocity before it moved, for example a rocket steering.</returns>
    Vector3 Step(Entity projectile, float time, float length);

    /// <summary>
    /// Only move it, as in a tick that has been run before: nothing is touched and it does nothing by itself but
    /// repeat the push it gave itself then.
    /// </summary>
    void Coast(Entity projectile, Vector3 push, float time, float length);

    /// <summary>What would stop the projectile within the next <paramref name="length"/> seconds, or null.</summary>
    Entity? Ahead(Entity projectile, float length);
}
