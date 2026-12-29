using System.Collections.Generic;
using VortexArena.Engine.Effects;
using Xunit;

namespace VortexArena.Tests;

/// <summary>
/// [T76] The generation tokens behind EffectSystem's pooled burst release timers. A model of the pool drives
/// the same calls EffectSystem makes (rent in ConfigureBurst, capture the lease in ScheduleRelease, end it in
/// ReleaseBurst) to show that a stale timer from a node's previous rent cannot park its next effect.
/// </summary>
public class PoolLeasesTests
{
    private sealed class Node { }

    /// <summary>A pool shaped like EffectSystem's burst pool, with timers as queued closures.</summary>
    private sealed class BurstPoolModel
    {
        public readonly PoolLeases<Node> Leases = new();
        public readonly HashSet<Node> Live = new(ReferenceEqualityComparer.Instance);
        public readonly Stack<Node> Idle = new();
        public readonly List<System.Action> PendingTimers = new();

        public Node Spawn()
        {
            Node n = Idle.Count > 0 ? Idle.Pop() : new Node();
            Live.Add(n);
            Leases.Rent(n);                       // ConfigureBurst
            ulong lease = Leases.Current(n);      // ScheduleRelease
            PendingTimers.Add(() => { if (Leases.IsCurrent(n, lease)) Release(n); });
            return n;
        }

        public void Release(Node n)               // ReleaseBurst (idempotent)
        {
            if (!Live.Remove(n))
                return;
            Leases.End(n);
            Idle.Push(n);
        }

        public void ClearTransients()
        {
            foreach (Node n in new List<Node>(Live))
                Release(n);
        }
    }

    [Fact]
    public void Leases_are_unique_and_nonzero_and_supersede()
    {
        var leases = new PoolLeases<Node>();
        var a = new Node();
        ulong l1 = leases.Rent(a);
        ulong l2 = leases.Rent(a);
        Assert.NotEqual(0UL, l1);
        Assert.NotEqual(l1, l2);
        Assert.False(leases.IsCurrent(a, l1));
        Assert.True(leases.IsCurrent(a, l2));
        Assert.Equal(l2, leases.Current(a));
        Assert.True(leases.End(a));
        Assert.False(leases.End(a));
        Assert.Equal(0UL, leases.Current(a));
        Assert.False(leases.IsCurrent(a, 0UL));
    }

    [Fact]
    public void Stale_timer_after_ClearTransients_does_not_park_the_rerented_effect()
    {
        var pool = new BurstPoolModel();
        Node first = pool.Spawn();
        pool.ClearTransients();                   // replay seek returns the burst early
        Node second = pool.Spawn();               // the next effect re-rents the same node
        Assert.Same(first, second);

        pool.PendingTimers[0]();                  // the first rent's release timer fires
        Assert.Contains(second, pool.Live);       // the new effect keeps running

        pool.PendingTimers[1]();                  // its own timer still releases it
        Assert.DoesNotContain(second, pool.Live);
        Assert.Single(pool.Idle);
    }

    [Fact]
    public void Stale_timer_after_an_early_cull_does_not_park_the_rerented_effect()
    {
        var pool = new BurstPoolModel();
        Node n = pool.Spawn();
        pool.Release(n);                          // Track's MaxLiveEffects cull
        pool.Spawn();
        pool.PendingTimers[0]();
        Assert.Contains(n, pool.Live);
    }

    [Fact]
    public void Timer_releases_normally_when_nothing_intervened_and_clear_disarms_all()
    {
        var pool = new BurstPoolModel();
        Node a = pool.Spawn();
        pool.PendingTimers[0]();
        Assert.DoesNotContain(a, pool.Live);

        Node b = pool.Spawn();
        pool.Leases.Clear();                      // _ExitTree
        pool.PendingTimers[1]();
        Assert.Contains(b, pool.Live);            // disarmed; teardown frees the node itself
        Assert.Equal(0, pool.Leases.Count);
    }
}
