// Camera paths (T75) — a time-addressable entity sampler over a recorded .xgd, for scripted cameras and capture.
//
// Design note. The replay's own camera sampler (InterpolatedEntitySampler over the client's snapshot buffer) only
// answers for "now": it keeps two snapshots per entity. A cinematic script must be answerable at ANY demo time —
// that is the purity contract a video capture checks (CameraDirectorCore.CanEvaluateDeterministically) — and chase
// smoothing looks a fraction of a second back. This sampler owns a PRIVATE DemoPlayback over the same file (never
// the replay host's, whose playhead belongs to the viewer) and answers from the recorded data itself:
//
//   * State is taken on the recorded tick grid (k × TickSeconds) and cached per tick, so consecutive frames reuse
//     ticks and a forward-moving camera costs one forward AdvanceTo per new tick; only a jump outside the cache
//     re-seeks (the playback's keyframe seek). A time between two ticks is blended here exactly as DemoPlayback
//     blends its injected set (origin lerp, shortest-arc angle lerp; no blend across a teleport, a respawn or a
//     1000-unit jump), so the answer equals what the replay host injects at that playhead.
//   * Every answer is a function of the two tick states around t, and each tick state is a function of the file
//     (a seek lands where linear play does — DemoPlayback's T76 contract; a test pins it here too). Hence the same t
//     gives the same pose regardless of call order or seek history.
//   * View angles are the format-v3 recorded per-player view angles (EntityPose.ViewAngles), so a first-person
//     Follow shot looks where the player looked. A v2 demo has none, and the shot falls back to body yaw.
//
// Ids are the replay id space (DemoPlayback.RemapId), the same ids the replay's own sampler reports.
using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Net.Camera;

namespace VortexArena.Net.Demo;

/// <summary>[T75] <see cref="IEntitySampler"/> at any demo time, over a private <see cref="DemoPlayback"/>.</summary>
public sealed class DemoTimeEntitySampler : IEntitySampler, IDisposable
{
    /// <summary>Ticks kept decoded (about 2.7 s at 72 Hz): a chase window plus a blend's look-back fit easily.</summary>
    public const int CacheTicks = 192;

    /// <summary>Further ahead than this the sampler seeks instead of playing every tick forward (a keyframe interval
    /// is 144 ticks by default, so a seek decodes no more than that).</summary>
    public const int MaxForwardTicks = 256;

    private const float MaxLerpDistance = 1000f;

    /// <summary>Ticks played (and cached) behind a sought tick: covers the default chase smoothing window and a
    /// typical blend's look-back at 72 Hz without a second seek.</summary>
    public const int SeekLookbackTicks = 48;

    private readonly DemoPlayback _playback;
    private readonly bool _owns;
    private readonly object _sync = new();
    private readonly Dictionary<long, TickState> _cache = new();
    private readonly Queue<long> _order = new();
    private readonly Dictionary<int, NetEntityState> _scratch = new();
    private long _cursorTick = long.MinValue;      // the tick the private playback's playhead sits on
    private long _lastTick = -1;

    private sealed class TickState
    {
        public readonly Dictionary<int, (NetEntityState State, Vector3? View)> Entities = new();
    }

    /// <summary>Wrap <paramref name="playback"/>, which must be PRIVATE to this sampler (its playhead is moved).</summary>
    public DemoTimeEntitySampler(DemoPlayback playback, bool ownsPlayback = true)
    {
        _playback = playback ?? throw new ArgumentNullException(nameof(playback));
        _owns = ownsPlayback;
        // Nothing listens to this playback's events: skip the marker and loop bookkeeping a replay host needs.
        _playback.DiscontinuityMarkers = false;
        _playback.RebuildLoops = false;
        _playback.Paused = false;
        TickSeconds = _playback.TickSeconds > 0 ? _playback.TickSeconds : 1.0 / 72.0;
        Duration = _playback.Duration;
    }

    /// <summary>Open the demo at <paramref name="path"/> a second time, for this sampler alone.</summary>
    public static DemoTimeEntitySampler Open(string path) => new(DemoPlayback.OpenFile(path));

    /// <summary>The recorded tick period: the grid states are taken on (and the chase-smoothing grid).</summary>
    public double TickSeconds { get; }

    /// <summary>Demo length, seconds.</summary>
    public double Duration { get; }

    /// <summary>The demo header (roster, parity) of the file this sampler reads.</summary>
    public DemoHeaderInfo Header => _playback.Header;

    /// <summary>Any demo time is answered from the file: deterministic and order-independent.</summary>
    public bool IsTimeAddressable => true;

    /// <summary>Count of keyframe seeks taken so far (cache misses behind the cursor) — for tests and diagnostics.</summary>
    public int Seeks { get; private set; }

    /// <summary>The entities present at the last tick asked about (the start of the demo before any question).</summary>
    public void GetEntities(List<CameraEntity> into)
    {
        into.Clear();
        lock (_sync)
        {
            TickState s = Tick(Math.Max(0, _lastTick));
            var ids = new List<int>(s.Entities.Keys);
            ids.Sort();
            foreach (int id in ids)
            {
                NetEntityState e = s.Entities[id].State;
                if (e.Kind == NetEntityKind.None)
                    continue;
                into.Add(new CameraEntity(id, InterpolatedEntitySampler.MapKind(e.Kind), e.Colormap,
                    (e.Flags & NetEntityFlags.Dead) != 0));
            }
        }
    }

    public bool TrySample(int id, double time, out EntityPose pose)
    {
        pose = default;
        if (!double.IsFinite(time))
            return false;
        lock (_sync)
        {
            double t = Math.Clamp(time, 0.0, Duration);
            double g = t / TickSeconds;
            long k = (long)Math.Floor(g);
            float f = (float)(g - k);
            long last = (long)Math.Floor(Duration / TickSeconds);
            if (k >= last)
            {
                k = Math.Max(0, last);
                f = 0f;
            }
            TickState a = Tick(k);
            _lastTick = k;
            if (!a.Entities.TryGetValue(id, out (NetEntityState State, Vector3? View) sa))
                return false;
            if (f > 1e-6f)
            {
                TickState b = Tick(k + 1);
                if (b.Entities.TryGetValue(id, out (NetEntityState State, Vector3? View) sb) && CanBlend(sa.State, sb.State))
                {
                    Vector3 origin = Vector3.Lerp(sa.State.Origin, sb.State.Origin, f);
                    Vector3 angles = LerpAngles(sa.State.Angles, sb.State.Angles, f);
                    Vector3? view = sa.View is { } va && sb.View is { } vb ? LerpAngles(va, vb, f) : sa.View;
                    pose = new EntityPose(origin, angles, view);
                    return true;
                }
            }
            pose = new EntityPose(sa.State.Origin, sa.State.Angles, sa.View);
            return true;
        }
    }

    /// <summary>DemoPlayback.CanBlend: no blend into a teleport, across a respawn or a change of kind, or over a jump.</summary>
    private static bool CanBlend(in NetEntityState a, in NetEntityState b)
        => (b.Flags & NetEntityFlags.Teleported) == 0
           && a.Kind == b.Kind
           && ((a.Flags ^ b.Flags) & NetEntityFlags.SpawnParity) == 0
           && Vector3.DistanceSquared(a.Origin, b.Origin) < MaxLerpDistance * MaxLerpDistance;

    private static Vector3 LerpAngles(Vector3 a, Vector3 b, float f)
        => new(DemoPlayback.LerpAngle(a.X, b.X, f), DemoPlayback.LerpAngle(a.Y, b.Y, f), DemoPlayback.LerpAngle(a.Z, b.Z, f));

    /// <summary>The state at recorded tick <paramref name="k"/> (lock held): cached, played forward to, or sought.</summary>
    private TickState Tick(long k)
    {
        if (_cache.TryGetValue(k, out TickState? hit))
            return hit;
        if (k > _cursorTick && _cursorTick != long.MinValue && k - _cursorTick <= MaxForwardTicks)
        {
            // Forward: play through every tick on the way, caching each (the next frames will want them).
            TickState? s = null;
            for (long j = _cursorTick + 1; j <= k; j++)
            {
                _playback.AdvanceTo(j * TickSeconds);
                _cursorTick = j;
                s = Capture(j);
            }
            return s!;
        }
        // Seek BEHIND k and play forward to it, caching every tick on the way. Two reasons:
        //   * a seek stamps every entity Teleported on its next copy; that first copy (at the tick the seek landed
        //     on) is consumed and discarded, so only a Teleported a real recorded discontinuity sets reaches the
        //     cache, and tick k is reached exactly as forward play reaches it;
        //   * a camera that lands somewhere new looks back next (chase smoothing, a blend's previous shot), and the
        //     ticks behind k are then already here instead of costing one seek each.
        long from = Math.Max(0, k - SeekLookbackTicks - 1);
        _playback.Seek(from * TickSeconds);
        Seeks++;
        _playback.ClearPendingEvents();
        _scratch.Clear();
        _playback.CopyEntities(_scratch, 0f);
        _cursorTick = from;
        if (k == from)
            return Capture(k); // tick 0: nothing before it, and nothing to discard
        TickState? state = null;
        for (long j = from + 1; j <= k; j++)
        {
            _playback.AdvanceTo(j * TickSeconds);
            _cursorTick = j;
            state = Capture(j);
        }
        return state!;
    }

    private TickState Capture(long k)
    {
        _playback.ClearPendingEvents();
        _scratch.Clear();
        _playback.CopyEntities(_scratch, 0f);
        if (!_cache.TryGetValue(k, out TickState? s))
        {
            s = new TickState();
            _cache[k] = s;
            _order.Enqueue(k);
            while (_order.Count > CacheTicks)
                _cache.Remove(_order.Dequeue());
        }
        s.Entities.Clear();
        foreach (KeyValuePair<int, NetEntityState> kv in _scratch)
        {
            Vector3? view = _playback.TryGetViewAngles(kv.Key, out Vector3 v) ? v : null;
            s.Entities[kv.Key] = (kv.Value, view);
        }
        return s;
    }

    public void Dispose()
    {
        if (_owns)
            _playback.Dispose();
    }
}
