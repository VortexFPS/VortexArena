using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>A trace through the map and its brush models, past players and monsters.</summary>
public delegate TraceResult StairTrace(Vector3 from, Vector3 mins, Vector3 maxs, Vector3 to);

/// <summary>
/// What <see cref="StairSmoother"/> asks about the world. It looks with the player's own hull, so that what it finds
/// is where the movement code will climb or drop. Only asked when a height changed without a reason, so a player on
/// level floor or in the air costs nothing.
/// </summary>
public sealed class StairProbe(StairTrace trace)
{
    /// <summary>The highest step a player climbs (sv_stepheight).</summary>
    public float StepHeight = 31f;

    // The lower half of the hull: a low ceiling does not hide the next step.
    private static readonly Vector3 Mins = new(-16f, -16f, -24f), Maxs = new(16f, 16f, 25f);
    private const float Coarse = 8f;

    /// <summary>
    /// Finds the next step of a staircase. <paramref name="origin"/> is where the player's hull stands,
    /// <paramref name="direction"/> the unit level direction of travel, <paramref name="up"/> whether the steps
    /// climb. Answers the level normal of the riser (pointing back at the player), the distance to it measured along
    /// that normal, and where the hull stands <paramref name="beyond"/> it. False when the floor carries on, or ends in a wall or a
    /// real drop.
    /// </summary>
    public bool Look(Vector3 origin, Vector2 direction, float range, bool up,
        out Vector2 normal, out float distance, out Vector3 beyond)
    {
        Vector3 along = new(direction, 0f);
        return up ? Up(out normal, out distance, out beyond) : Down(out normal, out distance, out beyond);

        TraceResult Sweep(Vector3 from, Vector3 to) => trace(from, Mins, Maxs, to);

        bool Up(out Vector2 n, out float gap, out Vector3 past)
        {
            n = default;
            gap = 0f;
            past = origin;
            Vector3 from = origin + new Vector3(0f, 0f, 0.25f);
            TraceResult ahead = Sweep(from, from + along * range);
            if (ahead.StartSolid || ahead.Fraction >= 1f || ahead.PlaneNormal.Z > 0.7f) return false;
            Vector2 face = new(ahead.PlaneNormal.X, ahead.PlaneNormal.Y);
            if (face.LengthSquared() < 0.01f) return false;
            face = Vector2.Normalize(face);
            float across = -Vector2.Dot(face, direction);
            if (across < 0.1f) return false;
            Vector3 over = ahead.EndPos + along * (1f / across);
            TraceResult top = Sweep(over + new Vector3(0f, 0f, StepHeight), over);
            if (top.StartSolid || top.Fraction >= 1f || top.PlaneNormal.Z <= 0.7f) return false; // a wall
            n = face;
            gap = MathF.Max(-Vector2.Dot(face, new(ahead.EndPos.X - origin.X, ahead.EndPos.Y - origin.Y)), 0f);
            past = top.EndPos;
            return past.Z - origin.Z > 1f;
        }

        bool Down(out Vector2 n, out float gap, out Vector3 past)
        {
            n = -direction; // where the hull leaves an edge, its face is not to be had from above
            gap = 0f;
            past = origin;
            float level = origin.Z, near = 0f;
            for (float far = Coarse; far <= range; far += Coarse)
            {
                if (!FloorAt(far, out float z)) return false;
                if (z > level + 1f) return false;
                if (z < level - 1f)
                {
                    float below = z;
                    for (int i = 0; i < 4; i++)
                    {
                        float mid = 0.5f * (near + far);
                        if (!FloorAt(mid, out float there)) return false;
                        if (there < level - 1f) (far, below) = (mid, there);
                        else (near, level) = (mid, there);
                    }
                    gap = far;
                    past = new(origin.X + direction.X * far, origin.Y + direction.Y * far, below);
                    return below - level < -2f; // less over half a unit is a ramp
                }
                (near, level) = (far, z);
            }
            return false;

            bool FloorAt(float at, out float z)
            {
                Vector3 from = origin + along * at + new Vector3(0f, 0f, 0.25f);
                TraceResult hit = Sweep(from, from - new Vector3(0f, 0f, StepHeight + 1f));
                z = hit.EndPos.Z;
                return !hit.StartSolid && hit.Fraction < 1f && hit.PlaneNormal.Z > 0.7f;
            }
        }
    }

    /// <summary>The floor under the hull of a player whose floor is not known. False when there is none.
    /// <paramref name="mover"/> says it is a brush model: a lift, a train or a door.</summary>
    public bool Floor(Vector3 origin, out Vector3 normal, out bool mover)
    {
        TraceResult hit = trace(origin + new Vector3(0f, 0f, 1f), Mins, Maxs, origin - new Vector3(0f, 0f, 6f));
        normal = hit.PlaneNormal;
        mover = hit.Ent is { Solid: Solid.Bsp };
        return !hit.StartSolid && hit.Fraction < 1f && normal.Z > 0.7f;
    }

    /// <summary>
    /// How much of a positive offset there is room for above the eye. Walking down stairs under a low ceiling, a
    /// view that is still on its way down must not look through it.
    /// </summary>
    public float UnderCeiling(Vector3 eye, float offset)
    {
        const float near = 4f; // the view needs this much around it
        if (offset <= 10f - near) return offset; // the hull ends 10 above the eye
        TraceResult up = trace(eye, Vector3.Zero, Vector3.Zero, eye + new Vector3(0f, 0f, offset + near));
        return up.StartSolid ? 0f : Math.Clamp(up.EndPos.Z - eye.Z - near, 0f, offset);
    }
}
