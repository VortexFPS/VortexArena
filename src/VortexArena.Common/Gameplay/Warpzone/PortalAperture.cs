using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Math;
using VortexArena.Common.Services;

namespace VortexArena.Common.Gameplay;

/// <summary>Shared placement, collision and window geometry for the Portal Gun.</summary>
public static class PortalAperture
{
    public const float Radius = 48f;
    // Stand just proud of the BSP trace epsilon so point sweeps hit the portal before the wall.
    public const float Skin = 0.25f;

    public static Vector3 Angles(Vector3 normal, Vector3 right)
    {
        // Keep walls upright. On floors and ceilings the shot determines the exit heading.
        if (MathF.Abs(normal.Z) > 0.99f && right.LengthSquared() > 0.001f)
            return QMath.FixedVecToAngles2(normal, Vector3.Cross(right, normal));
        return QMath.FixedVecToAngles(normal);
    }

    public static bool Fits(ITraceService trace, Vector3 hit, Vector3 normal, Entity? shooter)
    {
        if (!float.IsFinite(hit.LengthSquared()) || !(normal.LengthSquared() > 0.99f)) return false;
        normal = Vector3.Normalize(normal);
        QMath.AngleVectors(QMath.FixedVecToAngles(normal), out _, out var right, out var up);

        // A clear box alone also passes on a thin post or at the lip of a ledge.
        // Sample the backing plane across the whole footprint, including all four corners.
        for (int x = -2; x <= 2; x++)
        for (int y = -2; y <= 2; y++)
        {
            var point = hit + (right * x + up * y) * ((Radius - Skin) / 2);
            var face = trace.Trace(point + normal * 2, default, default, point - normal * 2,
                MoveFilter.WorldOnly, shooter);
            if (face.StartSolid || face.Fraction >= 1 || Vector3.Dot(face.PlaneNormal, normal) < 0.9999f
                || MathF.Abs(Vector3.Dot(face.EndPos - hit, normal)) > Skin
                || (face.DpHitQ3SurfaceFlags & (2 | 4 | 16 | 128)) != 0 // slick, sky, noimpact, nodraw
                || (face.DpHitContents & 256) != 0) return false;
        }

        // Sweep the projected opening through the approach space. For angled faces,
        // use thin strips to keep the axis-aligned hull out of the supporting wall.
        int strips = Vector3.Dot(Vector3.Abs(normal), Vector3.One) < 1.001f ? 1 : 16;
        float half = Radius / strips;
        for (int i = 0; i < strips; i++)
        {
            Vector3 center = hit + right * ((2 * i + 1) * half - Radius);
            Vector3 extent = Vector3.Abs(right) * half + Vector3.Abs(up) * Radius;
            float support = Vector3.Dot(extent, Vector3.Abs(normal));
            var space = trace.Trace(center + normal * (support + Skin), -extent, extent,
                center + normal * (2 * Radius), MoveFilter.NoMonsters, shooter);
            if (space.StartSolid || space.AllSolid || space.Fraction < 1) return false;
        }
        return true;
    }

    // Project the leading support point of a projectile's hull onto a portal
    // normal. A point projectile has zero support, a box meets the wall sooner.
    public static float Support(Vector3 normal, Vector3 mins, Vector3 maxs)
        => Vector3.Dot(Vector3.Abs(normal), (maxs - mins) * 0.5f)
            - Vector3.Dot(normal, (maxs + mins) * 0.5f);

    public static Vector3 Exit(Warpzone zone, Vector3 hit, Vector3 mins, Vector3 maxs)
    {
        var t = zone.Transform;
        if (!zone.IsGunPortal) return t.TransformOrigin(hit);
        var contact = hit - t.InForward * Support(t.InForward, mins, maxs);
        return t.TransformOrigin(contact) + t.OutForward * Support(t.OutForward, mins, maxs);
    }

    public static bool Inside(Vector3 offset, Vector3 normal, float radius = Radius)
        => (offset - normal * Vector3.Dot(offset, normal)).LengthSquared() <= radius * radius;
}
