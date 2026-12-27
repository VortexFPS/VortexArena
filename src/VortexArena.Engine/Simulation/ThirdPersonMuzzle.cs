using System;
using System.Numerics;

namespace VortexArena.Engine.Simulation;

/// <summary>
/// Where the shots of a player who is watched from outside begin on screen: at the barrel of the gun in the hand.
///
/// <para>The server starts every shot at the shooter's eye plus the first-person gun offset, at the place it knew the
/// shooter to be. Seen from behind that is wrong twice. The third-person gun is held elsewhere, and the body on
/// screen is predicted ahead of the server by the round trip, so a runner's rocket would come out behind their back.
/// Only the picture is moved; what the shot hits stays the server's business. Quake space throughout.</para>
/// </summary>
public static class ThirdPersonMuzzle
{
    /// <summary>Further apart than this the gun and the shot do not belong together (a teleport, a warpzone between
    /// them, a projectile that only now came into view), and the shot is left where the server put it.</summary>
    public const float MaxShift = 160f;

    public const float MinBlendTime = 0.1f, MaxBlendTime = 0.35f;

    private static bool Belongs(Vector3 muzzle, Vector3 origin)
        => Vector3.DistanceSquared(muzzle, origin) <= MaxShift * MaxShift; // false for NaN too

    /// <summary>Where to play a burst the server placed at <paramref name="origin"/>.</summary>
    public static Vector3 BurstOrigin(Vector3 muzzle, Vector3 origin) => Belongs(muzzle, origin) ? muzzle : origin;

    /// <summary>The start of a beam or tracer that ends at <paramref name="end"/>. The end never moves. A gun that
    /// already pokes past the end (a wall right in front) keeps the server's start, or the beam would run backwards.</summary>
    public static Vector3 BeamStart(Vector3 muzzle, Vector3 origin, Vector3 end)
        => Belongs(muzzle, origin) && Vector3.Dot(end - muzzle, end - origin) > 0f ? muzzle : origin;

    /// <summary>A curved beam from the muzzle: the first point moves all the way, the last stays, those between
    /// follow in proportion. Returns the same array when nothing has to move.</summary>
    public static Vector3[] BeamPath(Vector3 muzzle, Vector3[] points)
    {
        if (points.Length < 2) return points;
        Vector3 shift = BeamStart(muzzle, points[0], points[^1]) - points[0];
        if (shift == Vector3.Zero) return points;
        var moved = new Vector3[points.Length];
        for (int i = 0; i < points.Length; i++)
            moved[i] = points[i] + shift * (1f - (float)i / (points.Length - 1));
        return moved;
    }

    /// <summary>How far to draw a new projectile from its true place at first, so it leaves the barrel.</summary>
    public static Vector3 ProjectileOffset(Vector3 muzzle, Vector3 origin)
        => Belongs(muzzle, origin) ? muzzle - origin : Vector3.Zero;

    /// <summary>How long that offset takes to vanish: long enough that the projectile never appears to stop or fly
    /// backwards while its true place catches up.</summary>
    public static float BlendTime(Vector3 offset, float speed)
        => speed > 1f ? Math.Clamp(offset.Length() / (0.5f * speed), MinBlendTime, MaxBlendTime) : MinBlendTime;

    /// <summary>The offset left <paramref name="age"/> seconds after the shot.</summary>
    public static Vector3 OffsetAt(Vector3 offset, float age, float blendTime)
    {
        if (age >= blendTime) return Vector3.Zero;
        float t = Math.Clamp(age / blendTime, 0f, 1f);
        return offset * (1f - t * t * (3f - 2f * t));
    }
}
