using System;
using System.Collections.Generic;
using System.Numerics;

namespace VortexArena.Server;

/// <summary>
/// Lightweight, zero-allocation server-side context tracker for defensive gameplay telemetry (<c>.vxac</c>).
/// Tracks each player's most recent audible positional sound emission (footsteps, jumps, weapon fire, pickups)
/// and each <c>(viewer, target)</c> pair's continuous line-of-sight (<c>LOS</c>) onset and last-seen times so
/// shot and visibility records carry exact perceptual reaction context without exposing player identities.
/// </summary>
public sealed class ServerCombatContextTracker
{
    public const float MaxTrackedAgeSeconds = 10f;
    private const float ContinuousLosGapSeconds = 0.20f;

    private struct PairLosState
    {
        public float FirstContinuousLosTime;
        public float LastLosTime;
        public bool HasEverSeen;
        public bool InPvs;
        public bool HasLosNow;
    }

    private readonly Dictionary<int, float> _lastAudibleSoundTime = new();
    private readonly Dictionary<long, PairLosState> _pairLos = new();
    private readonly List<long> _pruneScratch = new();

    private static long PairKey(int viewerId, int targetId) => ((long)viewerId << 32) | (uint)targetId;

    public void Clear()
    {
        _lastAudibleSoundTime.Clear();
        _pairLos.Clear();
    }

    /// <summary>Stamp that player <paramref name="emitterNetId"/> emitted an audible positional sound at <paramref name="now"/>.</summary>
    public void RecordAudibleSound(int emitterNetId, float now)
    {
        if (emitterNetId > 0)
            _lastAudibleSoundTime[emitterNetId] = now;
    }

    /// <summary>Record current visibility truth for <paramref name="viewerNetId"/> observing <paramref name="targetNetId"/>.</summary>
    public void UpdatePairVisibility(int viewerNetId, int targetNetId, bool inPvs, bool hasDirectLos, float now)
    {
        if (viewerNetId <= 0 || targetNetId <= 0 || viewerNetId == targetNetId)
            return;
        long key = PairKey(viewerNetId, targetNetId);
        _pairLos.TryGetValue(key, out PairLosState st);
        st.InPvs = inPvs;
        st.HasLosNow = hasDirectLos;
        if (hasDirectLos)
        {
            if (!st.HasEverSeen || (now - st.LastLosTime) > ContinuousLosGapSeconds)
                st.FirstContinuousLosTime = now;
            st.LastLosTime = now;
            st.HasEverSeen = true;
        }
        _pairLos[key] = st;
    }

    public bool TryGetPairVisibility(int viewerNetId, int targetNetId, out bool inPvs, out bool hasLosNow)
    {
        if (_pairLos.TryGetValue(PairKey(viewerNetId, targetNetId), out PairLosState st))
        {
            inPvs = st.InPvs;
            hasLosNow = st.HasLosNow;
            return true;
        }
        inPvs = false;
        hasLosNow = false;
        return false;
    }

    /// <summary>Milliseconds since <paramref name="viewerNetId"/> continuously gained LOS on <paramref name="targetNetId"/>, or -1 if unseen.</summary>
    public float GetFirstLosAgeMs(int viewerNetId, int targetNetId, float now)
    {
        if (!_pairLos.TryGetValue(PairKey(viewerNetId, targetNetId), out PairLosState st) || !st.HasEverSeen)
            return -1f;
        float age = now - st.FirstContinuousLosTime;
        if (age < 0f || (now - st.LastLosTime) > MaxTrackedAgeSeconds)
            return -1f;
        return MathF.Min(age, MaxTrackedAgeSeconds) * 1000f;
    }

    /// <summary>Milliseconds since <paramref name="viewerNetId"/> last had direct LOS on <paramref name="targetNetId"/>, or -1 if stale/never.</summary>
    public float GetLastLosAgeMs(int viewerNetId, int targetNetId, float now)
    {
        if (!_pairLos.TryGetValue(PairKey(viewerNetId, targetNetId), out PairLosState st) || !st.HasEverSeen)
            return -1f;
        float age = now - st.LastLosTime;
        if (age < 0f || age > MaxTrackedAgeSeconds)
            return -1f;
        return age * 1000f;
    }

    /// <summary>Milliseconds since <paramref name="targetNetId"/> last emitted an audible positional sound, or -1 if silent/stale.</summary>
    public float GetLastSoundAgeMs(int targetNetId, float now)
    {
        if (!_lastAudibleSoundTime.TryGetValue(targetNetId, out float t))
            return -1f;
        float age = now - t;
        if (age < 0f || age > MaxTrackedAgeSeconds)
            return -1f;
        return age * 1000f;
    }

    public void RemovePlayer(int netId)
    {
        _lastAudibleSoundTime.Remove(netId);
        if (_pairLos.Count == 0)
            return;
        _pruneScratch.Clear();
        foreach (long k in _pairLos.Keys)
        {
            int v = (int)(k >> 32);
            int t = (int)(uint)k;
            if (v == netId || t == netId)
                _pruneScratch.Add(k);
        }
        for (int i = 0; i < _pruneScratch.Count; i++)
            _pairLos.Remove(_pruneScratch[i]);
    }

    /// <summary>Angle in degrees between normalized <paramref name="forward"/> and the vector from <paramref name="eye"/> to <paramref name="targetCenter"/>.</summary>
    public static float AngleErrorDegrees(Vector3 eye, Vector3 forward, Vector3 targetCenter)
    {
        Vector3 delta = targetCenter - eye;
        float lenSq = delta.LengthSquared();
        if (lenSq < 1e-6f)
            return 0f;
        float dot = Vector3.Dot(forward, delta * (1f / MathF.Sqrt(lenSq)));
        dot = Math.Clamp(dot, -1f, 1f);
        return MathF.Acos(dot) * (180f / MathF.PI);
    }
}
