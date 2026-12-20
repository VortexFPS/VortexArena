using System;
using System.Numerics;

namespace VortexArena.Common.Gameplay.Waypoints;

/// <summary>Screen-space geometry from Draw_WaypointSprite. Inward points from the arrow tip to its label.</summary>
public readonly record struct WaypointLayout(Vector2 Tip, Vector2 Inward)
{
    // Use homogeneous coordinates so a point behind the camera retains its true bearing.
    // The projected Y axis runs upwards, while the screen Y axis runs downwards.
    public static WaypointLayout Project(Vector4 clip, Vector2 screen, Vector2 min, Vector2 max, bool flipped)
    {
        Vector2 center = screen * 0.5f;
        Vector2 direction = new((flipped ? -clip.X : clip.X) * center.X, -clip.Y * center.Y);
        if (clip.W > 0f)
        {
            Vector2 point = center + direction / clip.W;
            if (point.X >= min.X && point.Y >= min.Y && point.X <= max.X && point.Y <= max.Y)
                return new(point, -Vector2.UnitY);
        }

        // Exactly behind has no sideways bearing. Put it at the bottom, pointing back.
        if (direction == Vector2.Zero) direction = Vector2.UnitY;
        // QC picks the dominant axis in normalized screen space, then applies that edge's inset.
        float factor = MathF.Abs(clip.X) > MathF.Abs(clip.Y)
            ? ((direction.X > 0f ? max.X : min.X) - center.X) / direction.X
            : ((direction.Y > 0f ? max.Y : min.Y) - center.Y) / direction.Y;
        return new(center + direction * factor, -Vector2.Normalize(direction));
    }

    // drawsprite_TextOrIcon: keep the label and the wider of it and the bar on the screen.
    public Vector2 LabelCenter(Vector2 screen, Vector2 size, float scale)
    {
        Vector2 align = new(Inward.X, Inward.Y * screen.X / screen.Y);
        align /= MathF.Max(MathF.Abs(align.X), MathF.Abs(align.Y));
        Vector2 anchor = Tip + Inward * ((9f + 1.5f * MathF.Sqrt(2f) + 4f) * scale);
        Vector2 half = Vector2.Min(size, screen) * 0.5f;
        return Vector2.Clamp(anchor + half * align, half, screen - half);
    }

    public static float DistanceAlpha(float distance, float maxDistance, float normal, float exponent)
    {
        if (maxDistance <= 0f) return 1f;
        if (distance >= maxDistance) return 0f;
        normal = System.Math.Clamp(normal, 0f, MathF.Max(0f, maxDistance - 1f));
        return MathF.Pow(MathF.Min(1f, (maxDistance - distance) / (maxDistance - normal)), exponent);
    }
}
