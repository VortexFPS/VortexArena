using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Framework;
using VortexArena.Common.Services;

namespace VortexArena.Server;

/// <summary>
/// Configuration for deterministic server-side line-of-sight (<c>LOS</c>) entity trace culling
/// (<c>sv_cullentities_trace*</c>). Layers multi-sample world-geometry occlusion traces with
/// velocity/latency peek-lookahead and a brief linger delay on top of coarse BSP PVS culling
/// (<c>sv_cullentities_pvs</c>) so clients do not receive positions of fully occluded enemies.
/// </summary>
public readonly record struct LosCullSettings(
    bool Enabled,
    bool PlayersOnly,
    bool CullSpectators,
    int SamplesPlayers,
    int SamplesOther,
    float EyeJitter,
    float Enlarge,
    float Expand,
    float DelayPlayers,
    float DelayOther,
    float BaseLookaheadSeconds,
    float MaxLookaheadSeconds)
{
    public const int MaxSamples = 32;

    public static readonly LosCullSettings Default = new(
        Enabled: true,
        PlayersOnly: true,
        CullSpectators: false,
        SamplesPlayers: 8,
        SamplesOther: 2,
        EyeJitter: 16f,
        Enlarge: 0f,
        Expand: 8f,
        DelayPlayers: 0.25f,
        DelayOther: 1.0f,
        BaseLookaheadSeconds: 0.05f,
        MaxLookaheadSeconds: 0.25f);

    public static LosCullSettings FromCvars(ICvarService cvars)
    {
        bool enabled = cvars.GetFloat("sv_cullentities_trace") != 0f;
        bool playersOnly = cvars.GetString("sv_cullentities_trace_players_only") is not { Length: > 0 }
            || cvars.GetFloat("sv_cullentities_trace_players_only") != 0f;
        bool cullSpectators = cvars.GetFloat("sv_cullentities_trace_spectators") != 0f;
        int samplesPlayers = ClampInt((int)cvars.GetFloat("sv_cullentities_trace_samples_players"), 1, MaxSamples, 8);
        int samplesOther = ClampInt((int)cvars.GetFloat("sv_cullentities_trace_samples"), 0, MaxSamples, 2);
        float eyeJitter = Math.Clamp(cvars.GetFloat("sv_cullentities_trace_eyejitter"), 0f, 64f);
        float enlarge = Math.Clamp(cvars.GetFloat("sv_cullentities_trace_enlarge"), 0f, 1f);
        float expand = Math.Clamp(cvars.GetFloat("sv_cullentities_trace_expand"), 0f, 64f);
        float delayPlayers = Math.Clamp(cvars.GetFloat("sv_cullentities_trace_delay_players"), 0f, 5f);
        float delayOther = Math.Clamp(cvars.GetFloat("sv_cullentities_trace_delay"), 0f, 5f);
        float maxLookahead = Math.Clamp(cvars.GetFloat("sv_cullentities_trace_lookahead_max"), 0f, 0.5f);
        return new LosCullSettings(
            Enabled: enabled,
            PlayersOnly: playersOnly,
            CullSpectators: cullSpectators,
            SamplesPlayers: samplesPlayers,
            SamplesOther: samplesOther,
            EyeJitter: eyeJitter,
            Enlarge: enlarge,
            Expand: expand,
            DelayPlayers: delayPlayers,
            DelayOther: delayOther,
            BaseLookaheadSeconds: 0.05f,
            MaxLookaheadSeconds: maxLookahead);
    }

    private static int ClampInt(int value, int min, int max, int fallback)
    {
        if (value == 0 && min > 0)
            return fallback;
        return value < min ? min : (value > max ? max : value);
    }
}

/// <summary>
/// Per-peer state for <see cref="ServerVisibilityCuller"/>: remembers the short linger deadline per entity
/// net-id so transient occlusion (thin pillars, corner micro-jitter) never flickers a visible opponent out,
/// plus a deterministic xorshift PRNG for jittered multi-sample traces.
/// </summary>
public sealed class PeerLosCullState
{
    public readonly Dictionary<int, float> VisibleUntil = new();
    public uint RngState;

    public PeerLosCullState(uint seed = 0x5A17_C0DEu)
    {
        RngState = seed == 0u ? 0x5A17_C0DEu : seed;
    }

    public void Clear() => VisibleUntil.Clear();

    public void PruneDeadEntities(Func<int, bool> isLive, List<int> scratch)
    {
        if (VisibleUntil.Count == 0)
            return;
        scratch.Clear();
        foreach (int id in VisibleUntil.Keys)
            if (!isLive(id))
                scratch.Add(id);
        for (int i = 0; i < scratch.Count; i++)
            VisibleUntil.Remove(scratch[i]);
    }

    internal float NextUnitFloat()
    {
        uint x = RngState;
        if (x == 0u) x = 0x5A17_C0DEu;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        RngState = x;
        return (x & 0x00FF_FFFFu) * (1f / 16777216f);
    }
}

/// <summary>
/// Deterministic server-side line-of-sight entity culler (wallhack mitigation). Evaluates world-geometry
/// visibility from one or more viewer eyes (primary eye + velocity/latency peek-lookahead eye + linked
/// warpzone exit eyes) to an entity's swept, expanded bounding box without heap allocations.
/// </summary>
public static class ServerVisibilityCuller
{
    /// <summary>
    /// Returns true if <paramref name="entityId"/> should remain visible to the viewer this tick — either
    /// because at least one world-only visibility trace reaches its expanded/swept bounding box or because
    /// its post-visibility linger window has not yet expired.
    /// </summary>
    public static bool CanSeeEntity(
        ITraceService trace,
        PeerLosCullState state,
        in LosCullSettings cfg,
        int entityId,
        bool isPlayer,
        float now,
        ReadOnlySpan<Vector3> viewerEyes,
        Vector3 viewerVelocity,
        float viewerPingSeconds,
        Vector3 boxMin,
        Vector3 boxMax,
        Vector3 targetVelocity,
        out bool directLosThisTick)
    {
        directLosThisTick = false;
        if (!cfg.Enabled || viewerEyes.IsEmpty)
        {
            directLosThisTick = true;
            return true;
        }
        if (cfg.PlayersOnly && !isPlayer)
        {
            directLosThisTick = true;
            return true;
        }

        int samples = isPlayer ? cfg.SamplesPlayers : cfg.SamplesOther;
        if (samples <= 0)
        {
            directLosThisTick = true;
            return true;
        }
        if (samples > LosCullSettings.MaxSamples)
            samples = LosCullSettings.MaxSamples;

        float lookahead = Math.Clamp(
            MathF.Max(0f, viewerPingSeconds) + cfg.BaseLookaheadSeconds,
            0f,
            cfg.MaxLookaheadSeconds);

        Vector3 primaryEye = viewerEyes[0];
        Vector3 lookaheadEye = primaryEye;
        bool hasLookaheadEye = false;
        if (lookahead > 0f && viewerVelocity.LengthSquared() > 4f)
        {
            Vector3 desiredEye = primaryEye + viewerVelocity * lookahead;
            TraceResult moveEye = trace.Trace(primaryEye, Vector3.Zero, Vector3.Zero, desiredEye, MoveFilter.WorldOnly, null);
            if (!moveEye.StartSolid && moveEye.Fraction > 0.05f)
            {
                float safeFrac = moveEye.Fraction >= 1f ? 1f : moveEye.Fraction * 0.9f;
                lookaheadEye = primaryEye + (desiredEye - primaryEye) * safeFrac;
                hasLookaheadEye = (lookaheadEye - primaryEye).LengthSquared() > 4f;
            }
        }

        // Sweep the target box forward along its velocity (clamped against solid walls so a player
        // running into a wall cannot bleed their swept bounds through to the other side).
        Vector3 sweptMin = boxMin;
        Vector3 sweptMax = boxMax;
        if (lookahead > 0f && targetVelocity.LengthSquared() > 4f)
        {
            Vector3 targetCenter = (boxMin + boxMax) * 0.5f;
            Vector3 desiredCenter = targetCenter + targetVelocity * lookahead;
            TraceResult moveTarget = trace.Trace(targetCenter, Vector3.Zero, Vector3.Zero, desiredCenter, MoveFilter.WorldOnly, null);
            if (!moveTarget.StartSolid && moveTarget.Fraction > 0.05f)
            {
                float safeFrac = moveTarget.Fraction >= 1f ? 1f : moveTarget.Fraction * 0.9f;
                Vector3 shift = (desiredCenter - targetCenter) * safeFrac;
                sweptMin = Vector3.Min(boxMin, boxMin + shift);
                sweptMax = Vector3.Max(boxMax, boxMax + shift);
            }
        }

        Vector3 size = sweptMax - sweptMin;
        Vector3 pad = size * cfg.Enlarge + new Vector3(cfg.Expand);
        Vector3 lo = sweptMin - pad;
        Vector3 hi = sweptMax + pad;
        Vector3 center = (lo + hi) * 0.5f;

        // Fast check: viewer already inside expanded target bounds.
        if (ContainsPoint(lo, hi, primaryEye))
        {
            directLosThisTick = true;
            StampVisible(state, entityId, now, isPlayer ? cfg.DelayPlayers : cfg.DelayOther);
            return true;
        }

        // 1. Primary eye + optional velocity/latency peek-lookahead eye + any visible warpzone exit eyes.
        bool seen = CanSeeBoxFromEye(trace, state, primaryEye, cfg.EyeJitter, lo, hi, center, samples);
        if (!seen && hasLookaheadEye)
            seen = CanSeeBoxFromEye(trace, state, lookaheadEye, 0f, lo, hi, center, Math.Min(samples, 4));
        for (int ei = 1; ei < viewerEyes.Length && !seen; ei++)
            seen = CanSeeBoxFromEye(trace, state, viewerEyes[ei], 0f, lo, hi, center, Math.Min(samples, 4));

        if (seen)
        {
            directLosThisTick = true;
            StampVisible(state, entityId, now, isPlayer ? cfg.DelayPlayers : cfg.DelayOther);
            return true;
        }

        // Linger window: keep recently seen entities briefly to avoid corner/pillar flicker.
        if (state.VisibleUntil.TryGetValue(entityId, out float until) && now <= until)
            return true;

        return false;
    }

    private static void StampVisible(PeerLosCullState state, int entityId, float now, float delay)
    {
        float deadline = now + MathF.Max(0f, delay);
        if (!state.VisibleUntil.TryGetValue(entityId, out float existing) || deadline > existing)
            state.VisibleUntil[entityId] = deadline;
    }

    private static bool CanSeeBoxFromEye(
        ITraceService trace,
        PeerLosCullState state,
        Vector3 eye,
        float eyeJitter,
        Vector3 lo,
        Vector3 hi,
        Vector3 center,
        int samples)
    {
        // Sample 0: direct center ray (unobstructed enemies resolve in 1 trace).
        if (RayReachesBox(trace, eye, center, lo, hi))
            return true;
        if (samples <= 1)
            return false;

        // Deterministic key points on the box (top/head, bottom/feet, left/right shoulders) before jittered
        // points so peeking heads or corners are reliably detected on the very first tick.
        for (int i = 1; i < samples; i++)
        {
            Vector3 targetPoint = i switch
            {
                1 => new Vector3(center.X, center.Y, hi.Z),       // head / upper peek
                2 => new Vector3(lo.X, center.Y, center.Z),       // -X edge
                3 => new Vector3(hi.X, center.Y, center.Z),       // +X edge
                4 => new Vector3(center.X, lo.Y, center.Z),       // -Y edge
                5 => new Vector3(center.X, hi.Y, center.Z),       // +Y edge
                6 => new Vector3(center.X, center.Y, lo.Z),       // feet / floor gap
                _ => new Vector3(
                    lo.X + (hi.X - lo.X) * state.NextUnitFloat(),
                    lo.Y + (hi.Y - lo.Y) * state.NextUnitFloat(),
                    lo.Z + (hi.Z - lo.Z) * state.NextUnitFloat()),
            };

            Vector3 start = eye;
            if (eyeJitter > 0f && i >= 4)
            {
                Vector3 jitterOffset = new(
                    (state.NextUnitFloat() * 2f - 1f) * eyeJitter,
                    (state.NextUnitFloat() * 2f - 1f) * eyeJitter,
                    (state.NextUnitFloat() * 2f - 1f) * (eyeJitter * 0.5f));
                Vector3 candidateStart = eye + jitterOffset;
                // Clamp jittered start against world geometry so jitter can never peek through a thin wall.
                TraceResult jitterStep = trace.Trace(eye, Vector3.Zero, Vector3.Zero, candidateStart, MoveFilter.WorldOnly, null);
                if (!jitterStep.StartSolid)
                {
                    float frac = jitterStep.Fraction >= 1f ? 1f : jitterStep.Fraction * 0.85f;
                    start = eye + jitterOffset * frac;
                }
            }

            if (RayReachesBox(trace, start, targetPoint, lo, hi))
                return true;
        }
        return false;
    }

    private static bool RayReachesBox(ITraceService trace, Vector3 start, Vector3 end, Vector3 lo, Vector3 hi)
    {
        TraceResult tr = trace.Trace(start, Vector3.Zero, Vector3.Zero, end, MoveFilter.WorldOnly, null);
        if (tr.StartSolid)
            return false;
        return tr.Fraction >= 1f || ContainsPoint(lo, hi, tr.EndPos);
    }

    private static bool ContainsPoint(Vector3 lo, Vector3 hi, Vector3 p)
        => p.X >= lo.X && p.X <= hi.X
        && p.Y >= lo.Y && p.Y <= hi.Y
        && p.Z >= lo.Z && p.Z <= hi.Z;
}
