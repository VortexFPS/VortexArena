using System;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;

namespace VortexArena.Common.Gameplay;

/// <summary>View-only queries for a rendered eye and its near-plane corners.</summary>
public static class WarpzoneView
{
    /// <summary>World-space AABB enclosing a warpzone trigger brush (exact for axis-aligned brushes; rotated
    /// Quake FLU bounding box when <c>brush.Angles != 0</c>).</summary>
    public static void TriggerWorldBounds(Entity brush, out Vector3 min, out Vector3 max)
    {
        if (brush.Angles == Vector3.Zero)
        {
            min = brush.Origin + brush.Mins;
            max = brush.Origin + brush.Maxs;
            return;
        }
        QMath.AngleVectors(brush.Angles, out Vector3 f, out Vector3 r, out Vector3 u);
        Vector3 l = -r;
        Vector3 localCenter = 0.5f * (brush.Mins + brush.Maxs);
        Vector3 half = 0.5f * (brush.Maxs - brush.Mins);
        Vector3 worldCenter = brush.Origin + f * localCenter.X + l * localCenter.Y + u * localCenter.Z;
        Vector3 worldHalf = Vector3.Abs(f) * half.X + Vector3.Abs(l) * half.Y + Vector3.Abs(u) * half.Z;
        min = worldCenter - worldHalf;
        max = worldCenter + worldHalf;
    }

    // The BSP trigger bounds approximate WarpZone_Find's brush query on the native client.
    private static bool Overlaps(Warpzone zone, Vector3 min, Vector3 max)
    {
        if (!zone.Linked || !zone.Transform.Valid || zone.Trigger is not { IsFreed: false } brush)
            return false;
        TriggerWorldBounds(brush, out Vector3 lo, out Vector3 hi);
        return lo.X <= max.X && hi.X >= min.X
            && lo.Y <= max.Y && hi.Y >= min.Y
            && lo.Z <= max.Z && hi.Z >= min.Z;
    }

    /// <summary>Recover a short continuous segment from two samples on opposite sides.
    /// Reject unrelated teleports, stale samples and jumps outside the aperture.</summary>
    public static bool TryUnfold(WarpzoneManager? zones, Vector3 from, Vector3 to, out WarpzoneTransform transform)
    {
        transform = default;
        if (zones is null || from == to) return false;
        var list = zones.Zones;
        int count = list.Count;
        if (count == 0) return false;
        float best = MathF.Min(Vector3.DistanceSquared(from, to), 256f * 256f);
        for (int i = 0; i < count; i++)
        {
            Warpzone zone = list[i];
            if (!zone.Linked || (!zone.IsGunPortal && zone.Owner is not null) || zone.Trigger is not { IsFreed: false }) continue;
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
        var list = zones.Zones;
        for (int i = 0, count = list.Count; i < count; i++)
        {
            Warpzone zone = list[i];
            if (zone.IsGunPortal || zone.Owner is not null || !Overlaps(zone, center - extent, center + extent)) continue;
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
        var list = zones.Zones;
        for (int i = 0, count = list.Count; i < count; i++)
        {
            Warpzone zone = list[i];
            if (zone.IsGunPortal || !Overlaps(zone, eye, eye))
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
        var list = zones.Zones;
        int count = list.Count;
        if (count == 0) return Vector3.Zero;

        Vector3 min = eye, max = eye;
        for (int c = 0; c < corners.Length; c++)
        {
            Vector3 corner = corners[c];
            min = Vector3.Min(min, corner);
            max = Vector3.Max(max, corner);
        }

        Vector3 shift = Vector3.Zero;
        float minDist = 0f;
        for (int i = 0; i < count; i++)
        {
            Warpzone zone = list[i];
            if (!Overlaps(zone, min, max))
                continue;
            WarpzoneTransform transform = zone.Transform;
            Vector3 normal = transform.InForward;
            if (Vector3.Dot(eye - transform.InOrigin, normal) < 0f)
                continue;

            for (int c = 0; c < corners.Length; c++)
            {
                float dist = Vector3.Dot(corners[c] - transform.InOrigin, normal);
                if (dist < minDist)
                {
                    minDist = dist;
                    shift = -dist * normal;
                }
            }
        }
        return shift;
    }

    /// <summary>Return the shortest acoustic origin for <paramref name="soundOrigin"/> relative to
    /// <paramref name="listener"/>, mapping through a linked map warpzone when listener and sound sit on
    /// the front sides of paired portals and the portal path is closer than the direct world distance.</summary>
    public static Vector3 ClosestSoundOrigin(WarpzoneManager? zones, Vector3 listener, Vector3 soundOrigin,
        float maxPortalDist = 1600f)
    {
        if (zones is null)
            return soundOrigin;
        var list = zones.Zones;
        int count = list.Count;
        if (count == 0)
            return soundOrigin;

        float bestDistSq = Vector3.DistanceSquared(listener, soundOrigin);
        float maxDistSq = maxPortalDist * maxPortalDist;
        Vector3 best = soundOrigin;
        for (int i = 0; i < count; i++)
        {
            Warpzone zone = list[i];
            if (!zone.Linked || (!zone.IsGunPortal && zone.Owner is not null) || !zone.Transform.Valid)
                continue;
            WarpzoneTransform t = zone.Transform;
            if (Vector3.Dot(listener - t.InOrigin, t.InForward) < 0f)
                continue;
            if (Vector3.Dot(soundOrigin - t.OutOrigin, t.OutForward) < 0f)
                continue;
            Vector3 virtualOrigin = t.Inverse().TransformOrigin(soundOrigin);
            float distSq = Vector3.DistanceSquared(listener, virtualOrigin);
            if (distSq < bestDistSq && distSq < maxDistSq)
            {
                bestDistSq = distSq;
                best = virtualOrigin;
            }
        }
        return best;
    }
}
