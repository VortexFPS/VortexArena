using System;
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Engine.Hud;

/// <summary>
/// One rendered screen-space directional damage arc around the crosshair.
/// <para>
/// <see cref="AngleRad"/> uses clockwise-from-top screen orientation:
/// <c>0</c> = attacker directly in front (top of crosshair),
/// <c>+π/2</c> = attacker to the viewer's right,
/// <c>±π</c> = attacker behind (bottom of crosshair),
/// <c>-π/2</c> = attacker to the viewer's left.
/// Converting to Godot 2D direction is simply <c>(sin(AngleRad), -cos(AngleRad))</c>.
/// </para>
/// </summary>
public readonly record struct DamageIndicatorArc(
    float AngleRad,
    float Alpha,
    float Intensity,
    float Damage);

/// <summary>
/// Pure Godot-free directional damage indicator tracker (Xonotic 2D damage arcs / arrows around the crosshair).
/// Stores world-space attacker origins so indicators stay locked toward the attacker as the player rotates,
/// scales duration (~0.6–0.9s) and intensity by damage amount, and merges overlapping hits from nearby angles.
/// </summary>
public sealed class DamageIndicatorState
{
    public const int MaxEntries = 16;
    public const float MinDurationSeconds = 0.60f;
    public const float MaxDurationSeconds = 0.90f;
    public const float HeavyDamageReference = 80f;
    public const float SpatialMergeDistance = 36f;
    public const float AngularMergeRadians = 22f * (MathF.PI / 180f);

    private struct Entry
    {
        public Vector3 SourceOrigin;
        public float Damage;
        public float StartTime;
        public float Duration;
        public float Intensity;
    }

    private readonly List<Entry> _entries = new(MaxEntries);

    /// <summary>Current number of stored entries (call <see cref="Prune"/> or <see cref="SampleArcs"/> to expire old hits).</summary>
    public int Count => _entries.Count;

    /// <summary>Clear all active indicators (e.g. on respawn, death, or spectator switch).</summary>
    public void Clear() => _entries.Clear();

    /// <summary>True when at least one hit has not yet expired at <paramref name="now"/>.</summary>
    public bool HasActive(float now)
    {
        Prune(now);
        return _entries.Count > 0;
    }

    /// <summary>Drop any entries whose fade duration has elapsed by <paramref name="now"/>.</summary>
    public void Prune(float now)
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            float elapsed = now - _entries[i].StartTime;
            if (elapsed < 0f || elapsed >= _entries[i].Duration)
                _entries.RemoveAt(i);
        }
    }

    /// <summary>
    /// Compute indicator duration (0.60–0.90s) scaled smoothly by damage amount.
    /// </summary>
    public static float ComputeDuration(float damage)
    {
        if (!float.IsFinite(damage) || damage <= 0f)
            return MinDurationSeconds;
        float t = Math.Clamp(damage / HeavyDamageReference, 0f, 1f);
        return MinDurationSeconds + (MaxDurationSeconds - MinDurationSeconds) * t;
    }

    /// <summary>
    /// Compute normalized visual intensity (0.35–1.0) scaled smoothly by damage amount.
    /// </summary>
    public static float ComputeIntensity(float damage)
    {
        if (!float.IsFinite(damage) || damage <= 0f)
            return 0.35f;
        float t = Math.Clamp(damage / HeavyDamageReference, 0f, 1f);
        return 0.35f + 0.65f * t;
    }

    /// <summary>
    /// Record an incoming hit originating at <paramref name="sourceOrigin"/> for <paramref name="damage"/> HP/AP
    /// at clock time <paramref name="now"/>. Nearby repeated hits refresh and stack intensity cleanly.
    /// </summary>
    public void AddHit(Vector3 sourceOrigin, float damage, float now)
    {
        if (!float.IsFinite(sourceOrigin.X) || !float.IsFinite(sourceOrigin.Y) || !float.IsFinite(sourceOrigin.Z))
            return;
        if (!float.IsFinite(damage) || damage <= 0f || !float.IsFinite(now))
            return;

        Prune(now);

        float mergeDistSq = SpatialMergeDistance * SpatialMergeDistance;
        for (int i = 0; i < _entries.Count; i++)
        {
            Entry e = _entries[i];
            if (Vector3.DistanceSquared(e.SourceOrigin, sourceOrigin) <= mergeDistSq)
            {
                float combinedDamage = MathF.Min(e.Damage + damage, 500f);
                // Bias source toward the newer hit while staying stable.
                e.SourceOrigin = Vector3.Lerp(e.SourceOrigin, sourceOrigin, 0.65f);
                e.Damage = combinedDamage;
                e.StartTime = now;
                e.Duration = ComputeDuration(combinedDamage);
                e.Intensity = ComputeIntensity(combinedDamage);
                _entries[i] = e;
                return;
            }
        }

        if (_entries.Count >= MaxEntries)
        {
            // Evict the entry with the lowest remaining fade fraction.
            int evictIdx = 0;
            float lowestRem = float.MaxValue;
            for (int i = 0; i < _entries.Count; i++)
            {
                float rem = 1f - Math.Clamp((now - _entries[i].StartTime) / _entries[i].Duration, 0f, 1f);
                if (rem < lowestRem)
                {
                    lowestRem = rem;
                    evictIdx = i;
                }
            }
            _entries.RemoveAt(evictIdx);
        }

        _entries.Add(new Entry
        {
            SourceOrigin = sourceOrigin,
            Damage = damage,
            StartTime = now,
            Duration = ComputeDuration(damage),
            Intensity = ComputeIntensity(damage),
        });
    }

    /// <summary>
    /// Compute the relative screen-space bearing in radians (<c>-π..+π</c>) from a viewer at
    /// <paramref name="viewerOrigin"/> facing Quake yaw <paramref name="viewerYawDeg"/> toward
    /// <paramref name="sourceOrigin"/>.
    /// <para>
    /// Quake axes: <c>+X</c> forward at yaw 0°, <c>+Y</c> left at yaw 0°, <c>+Z</c> up, yaw CCW around <c>+Z</c>.
    /// Result: <c>0</c> = front (top), <c>+π/2</c> = right, <c>±π</c> = behind (bottom), <c>-π/2</c> = left.
    /// </para>
    /// </summary>
    public static float ComputeRelativeAngleRad(Vector3 viewerOrigin, float viewerYawDeg, Vector3 sourceOrigin)
    {
        float dx = sourceOrigin.X - viewerOrigin.X;
        float dy = sourceOrigin.Y - viewerOrigin.Y;
        if (dx * dx + dy * dy < 1e-4f)
            return 0f;

        float yawRad = viewerYawDeg * (MathF.PI / 180f);
        float cosY = MathF.Cos(yawRad);
        float sinY = MathF.Sin(yawRad);

        // Quake forward = (cosY, sinY), right = fwd x up = (sinY, -cosY).
        float fwdDot = dx * cosY + dy * sinY;
        float rightDot = dx * sinY - dy * cosY;
        return MathF.Atan2(rightDot, fwdDot);
    }

    /// <summary>
    /// Sample all currently active directional arcs relative to the viewer's current origin and yaw,
    /// merging arcs that overlap within <see cref="AngularMergeRadians"/>.
    /// </summary>
    public void SampleArcs(Vector3 viewerOrigin, float viewerYawDeg, float now, List<DamageIndicatorArc> dest)
    {
        dest.Clear();
        Prune(now);
        if (_entries.Count == 0)
            return;

        for (int i = 0; i < _entries.Count; i++)
        {
            Entry e = _entries[i];
            float dx = e.SourceOrigin.X - viewerOrigin.X;
            float dy = e.SourceOrigin.Y - viewerOrigin.Y;
            if (dx * dx + dy * dy < 1e-4f)
                continue;

            float elapsed = now - e.StartTime;
            float remaining = Math.Clamp(1f - elapsed / e.Duration, 0f, 1f);
            if (remaining <= 0.001f)
                continue;

            // Smooth cubic-ish hold + fade so initial impact pops crisply and eases out cleanly.
            float fade = remaining < 0.75f
                ? remaining / 0.75f
                : 1f;
            fade = fade * fade * (3f - 2f * fade); // smoothstep fade-out
            float alpha = Math.Clamp(fade * (0.55f + 0.45f * e.Intensity), 0f, 1f);
            float angle = ComputeRelativeAngleRad(viewerOrigin, viewerYawDeg, e.SourceOrigin);

            // Merge with any already-sampled arc in the same angular sector.
            bool merged = false;
            for (int j = 0; j < dest.Count; j++)
            {
                DamageIndicatorArc existing = dest[j];
                float diff = WrapAngleDiff(angle - existing.AngleRad);
                if (MathF.Abs(diff) <= AngularMergeRadians)
                {
                    float totalDmg = existing.Damage + e.Damage;
                    float wNew = e.Damage / MathF.Max(1f, totalDmg);
                    float blendedAngle = WrapAngleDiff(existing.AngleRad + diff * wNew);
                    float blendedIntensity = Math.Clamp(
                        MathF.Max(existing.Intensity, e.Intensity) + 0.15f * MathF.Min(existing.Intensity, e.Intensity),
                        0f, 1f);
                    float blendedAlpha = Math.Clamp(MathF.Max(existing.Alpha, alpha), 0f, 1f);
                    dest[j] = new DamageIndicatorArc(blendedAngle, blendedAlpha, blendedIntensity, totalDmg);
                    merged = true;
                    break;
                }
            }

            if (!merged)
                dest.Add(new DamageIndicatorArc(angle, alpha, e.Intensity, e.Damage));
        }
    }

    private static float WrapAngleDiff(float rad)
    {
        while (rad > MathF.PI) rad -= 2f * MathF.PI;
        while (rad < -MathF.PI) rad += 2f * MathF.PI;
        return rad;
    }
}
