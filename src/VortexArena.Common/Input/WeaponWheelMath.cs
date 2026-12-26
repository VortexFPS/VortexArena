using System;

namespace VortexArena.Common.Input;

/// <summary>
/// Pure angular math and virtual-pointer helpers for the radial weapon wheel. Kept Godot-free so wedge
/// hit-testing, fixed-slot orientation, deadzone cancellation, and clamping are directly unit-tested.
/// </summary>
public static class WeaponWheelMath
{
    public const float TwoPi = MathF.PI * 2f;

    /// <summary>Center angle in radians (screen space: +X right, +Y down) for slot <paramref name="index"/> of
    /// <paramref name="slotCount"/>. Slot 0 sits straight up (-PI/2, 12 o'clock) and slots advance clockwise.</summary>
    public static float SlotCenterAngle(int index, int slotCount)
    {
        if (slotCount <= 0) return -MathF.PI * 0.5f;
        return -MathF.PI * 0.5f + index * (TwoPi / slotCount);
    }

    /// <summary>Start and end angles (in radians) of wedge <paramref name="index"/>, with an optional angular gap.</summary>
    public static (float Start, float End) SlotArc(int index, int slotCount, float gapRadians = 0f)
    {
        float step = TwoPi / System.Math.Max(1, slotCount);
        float center = SlotCenterAngle(index, slotCount);
        float half = MathF.Max(0.01f, step * 0.5f - gapRadians * 0.5f);
        return (center - half, center + half);
    }

    /// <summary>
    /// Map a pointer offset <c>(dx, dy)</c> from the wheel center (screen space, +Y down) to a fixed slot index
    /// in <c>[0, slotCount - 1]</c>, or <c>-1</c> when inside <paramref name="deadzoneRadius"/> (or past
    /// <paramref name="maxRadius"/> when a finite outer hit cap is given for menu clicks).
    /// </summary>
    public static int HitTest(float dx, float dy, int slotCount, float deadzoneRadius, float maxRadius = float.PositiveInfinity)
    {
        if (slotCount <= 0)
            return -1;
        float distSq = dx * dx + dy * dy;
        if (distSq < deadzoneRadius * deadzoneRadius)
            return -1;
        if (float.IsFinite(maxRadius) && distSq > maxRadius * maxRadius)
            return -1;

        float angle = MathF.Atan2(dy, dx);
        return AngleToSlot(angle, slotCount);
    }

    /// <summary>Map an angle in radians (screen space, +Y down) to the closest fixed slot index.</summary>
    public static int AngleToSlot(float angleRadians, int slotCount)
    {
        if (slotCount <= 0) return -1;
        float step = TwoPi / slotCount;
        // Shift so slot 0's boundary starts at (-PI/2 - step/2), then wrap into [0, 2*PI).
        float shifted = angleRadians + MathF.PI * 0.5f + step * 0.5f;
        shifted %= TwoPi;
        if (shifted < 0f) shifted += TwoPi;
        int idx = (int)MathF.Floor(shifted / step);
        return idx >= slotCount ? 0 : idx;
    }

    /// <summary>Clamp a virtual pointer vector so a fast mouse flick never runs far past the wheel rim,
    /// allowing instant direction reversals.</summary>
    public static (float X, float Y) ClampPointer(float x, float y, float maxRadius)
    {
        if (maxRadius <= 0f) return (0f, 0f);
        float lenSq = x * x + y * y;
        float maxSq = maxRadius * maxRadius;
        if (lenSq <= maxSq) return (x, y);
        float scale = maxRadius / MathF.Sqrt(lenSq);
        return (x * scale, y * scale);
    }

    /// <summary>Shortest-path angular lerp in radians.</summary>
    public static float LerpAngle(float from, float to, float t)
    {
        float diff = (to - from) % TwoPi;
        if (diff > MathF.PI) diff -= TwoPi;
        else if (diff < -MathF.PI) diff += TwoPi;
        return from + diff * System.Math.Clamp(t, 0f, 1f);
    }

    /// <summary>Smooth cubic ease-out for snappy open animation.</summary>
    public static float EaseOutCubic(float t)
    {
        t = System.Math.Clamp(t, 0f, 1f);
        float inv = 1f - t;
        return 1f - inv * inv * inv;
    }
}
