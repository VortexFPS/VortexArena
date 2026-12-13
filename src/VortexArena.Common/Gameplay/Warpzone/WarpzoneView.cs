using System;
using System.Numerics;

namespace VortexArena.Common.Gameplay;

/// <summary>View-only queries for a rendered eye and its near-plane corners.</summary>
public static class WarpzoneView
{
    // The BSP trigger bounds approximate WarpZone_Find's brush query on the native client.
    private static bool Overlaps(Warpzone zone, Vector3 min, Vector3 max)
    {
        if (!zone.Linked || !zone.Transform.Valid || zone.Trigger is not { IsFreed: false } brush)
            return false;
        Vector3 lo = brush.Origin + brush.Mins;
        Vector3 hi = brush.Origin + brush.Maxs;
        return lo.X <= max.X && hi.X >= min.X
            && lo.Y <= max.Y && hi.Y >= min.Y
            && lo.Z <= max.Z && hi.Z >= min.Z;
    }

    /// <summary>Recover a short continuous segment from two samples on opposite sides.
    /// Reject unrelated teleports, stale samples and jumps outside the aperture.</summary>
    public static bool TryUnfold(WarpzoneManager? zones, Vector3 from, Vector3 to, out WarpzoneTransform transform)
    {
        transform = default;
        if (zones is null) return false;
        float best = MathF.Min(Vector3.DistanceSquared(from, to), 256f * 256f);
        foreach (var zone in zones.Zones)
        {
            if (!zone.Linked || zone.Owner is not null || zone.Trigger is not { IsFreed: false }) continue;
            var t = zone.Transform;
            var unwrapped = t.Inverse().TransformOrigin(to);
            float distance = Vector3.DistanceSquared(from, unwrapped);
            if (distance >= best || Vector3.Dot(from - t.InOrigin, t.InForward) < 0f
                || Vector3.Dot(unwrapped - t.InOrigin, t.InForward) >= 0f) continue;
            if (WarpzoneTrace.FindCrossedZone(zones, from, unwrapped, null, out _, mapMovement: true) != zone)
                continue;
            transform = t;
            best = distance;
        }
        return transform.Valid;
    }

    /// <summary>Choose the nearest linked aperture intersecting the model bounds.</summary>
    public static Warpzone? Straddling(WarpzoneManager zones, Vector3 center, Vector3 extent)
    {
        Warpzone? closest = null;
        float best = float.PositiveInfinity;
        foreach (var zone in zones.Zones)
        {
            if (zone.Owner is not null || !Overlaps(zone, center - extent, center + extent)) continue;
            var t = zone.Transform;
            float distance = MathF.Abs(Vector3.Dot(center - t.InOrigin, t.InForward));
            if (distance >= best || distance >= Vector3.Dot(extent, Vector3.Abs(t.InForward))) continue;
            closest = zone;
            best = distance;
        }
        return closest;
    }

    public static Warpzone? FindCrossedZone(WarpzoneManager zones, Vector3 eye)
    {
        Warpzone? nearest = null;
        float nearestDist = float.NegativeInfinity;
        foreach (Warpzone zone in zones.Zones)
        {
            if (!Overlaps(zone, eye, eye))
                continue;
            WarpzoneTransform transform = zone.Transform;
            float dist = Vector3.Dot(eye - transform.InOrigin, transform.InForward);
            if (dist < 0f && dist > nearestDist)
            {
                nearest = zone;
                nearestDist = dist;
            }
        }
        return nearest;
    }

    /// <summary>Shift the eye along the entry normal by the deepest near-plane corner penetration.</summary>
    public static Vector3 NearClipShift(WarpzoneManager zones, Vector3 eye, ReadOnlySpan<Vector3> corners)
    {
        Vector3 min = eye, max = eye;
        foreach (Vector3 corner in corners)
        {
            min = Vector3.Min(min, corner);
            max = Vector3.Max(max, corner);
        }

        Vector3 shift = Vector3.Zero;
        float minDist = 0f;
        foreach (Warpzone zone in zones.Zones)
        {
            if (!Overlaps(zone, min, max))
                continue;
            WarpzoneTransform transform = zone.Transform;
            Vector3 normal = transform.InForward;
            if (Vector3.Dot(eye - transform.InOrigin, normal) < 0f)
                continue;

            foreach (Vector3 corner in corners)
            {
                float dist = Vector3.Dot(corner - transform.InOrigin, normal);
                if (dist < minDist)
                {
                    minDist = dist;
                    shift = -dist * normal;
                }
            }
        }
        return shift;
    }
}
