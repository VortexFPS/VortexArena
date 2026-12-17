using System.Collections.Generic;

namespace VortexArena.Engine.Effects;

/// <summary>
/// Generation tokens for pooled objects whose return to the pool is scheduled by a deferred callback (a
/// timer). Each rent gets a fresh, never-reused lease; a deferred release presents the lease it captured and
/// only wins while that lease is still current. A release by any other path (an early cull, a replay
/// <c>ClearTransients</c>) ends the lease, so when the object is rented again the stale timer from its
/// previous life finds a different lease and does nothing, instead of parking the new user's object early.
///
/// <para>Godot-free so the token logic is unit-testable; <c>game/client/EffectSystem</c> uses it for its
/// pooled <c>GpuParticles3D</c> bursts. Single-threaded (main thread), like the pool it guards.</para>
/// </summary>
public sealed class PoolLeases<T> where T : class
{
    private readonly Dictionary<T, ulong> _current = new(ReferenceEqualityComparer.Instance);
    private ulong _next;

    /// <summary>Number of objects currently holding a lease.</summary>
    public int Count => _current.Count;

    /// <summary>Start a new lease on <paramref name="item"/> (superseding any lease it still held) and return it.
    /// Leases are never 0 and never repeat.</summary>
    public ulong Rent(T item)
    {
        ulong lease = ++_next;
        _current[item] = lease;
        return lease;
    }

    /// <summary>The item's current lease, or 0 if it holds none.</summary>
    public ulong Current(T item) => _current.TryGetValue(item, out ulong lease) ? lease : 0UL;

    /// <summary>True while <paramref name="lease"/> is the item's live lease.</summary>
    public bool IsCurrent(T item, ulong lease) =>
        lease != 0UL && _current.TryGetValue(item, out ulong cur) && cur == lease;

    /// <summary>End the item's lease, whatever it is (an immediate release path). Returns whether it held one.</summary>
    public bool End(T item) => _current.Remove(item);

    /// <summary>Drop every lease (teardown). Any deferred release still pending becomes a no-op.</summary>
    public void Clear() => _current.Clear();
}
