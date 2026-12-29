using System.Numerics;
using VortexArena.Common.Framework;

namespace VortexArena.Common.Services;

/// <summary>Optional server steering for walking monsters. Goals are entity origins in world units.
/// A null result leaves the caller's local movement and obstacle handling in control.</summary>
public interface IMonsterNavigation
{
    Vector3? WalkTarget(Entity monster, Vector3 goal, float? stepHeight = null);
}
