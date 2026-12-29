using System.Numerics;

namespace VortexArena.Net;

/// <summary>
/// Remembers what the client's own projectiles have shown after they were fired: bounces, explosions, the marks
/// they left. The server reports the same things, and each may be shown only once, whichever side is first.
///
/// <para>Unlike a shot (<see cref="PredictedShotLedger"/>) a projectile can do the same thing several times, and
/// after a small difference in its path the two sides count its projectiles differently. So things are paired by
/// the command that fired it, what they are and roughly where they happened, and each pairs once.</para>
/// </summary>
public sealed class PredictedFlightLedger
{
    /// <summary>How far apart the two sides may place the same thing.</summary>
    private const float Reach = 96f;

    /// <summary>How long after the client the server may still report something.</summary>
    private const double ShownMemory = 2.0;

    /// <summary>How long after the server the client may still come to the same point of the flight.</summary>
    private const double ArrivedMemory = 0.5;

    private enum Side : byte { None, Client, Server }

    private struct Entry
    {
        public Side By;
        public uint Seq;
        public double Fired;
        public long Key;
        public Vector3 At;
        public double Time;
    }

    private readonly Entry[] _entries = new Entry[128];
    private int _next;

    /// <summary>The client's clock, for forgetting. Any clock that runs forward will do.</summary>
    public double Now { get; set; }

    /// <summary>Counts for the trace: things shown ahead, server copies left out, and tagged ones played on arrival.</summary>
    public int ShownCount { get; private set; }
    public int CoveredCount { get; private set; }
    public int ArrivedCount { get; private set; }

    /// <summary>
    /// The client's projectile from command <paramref name="seq"/>, which it ran at <paramref name="ran"/>, does
    /// something. False when the server's report of it was shown before, so that it must be left out.
    /// </summary>
    public bool Show(uint seq, double? ran, long key, Vector3 at)
    {
        if (seq == 0 || ran is not { } fired)
            return true;
        if (Take(Side.Server, ArrivedMemory, seq, fired, key, at))
            return false;
        Add(Side.Client, seq, fired, key, at);
        ShownCount++;
        return true;
    }

    /// <summary>
    /// The server reports the same. True when the client has shown it already. <paramref name="ran"/> is when
    /// the client ran the command, or null when it did not.
    /// </summary>
    public bool Covers(uint seq, double? ran, long key, Vector3 at)
    {
        if (seq == 0 || ran is not { } time)
            return false;
        if (Take(Side.Client, ShownMemory, seq, time, key, at))
        {
            CoveredCount++;
            return true;
        }
        Add(Side.Server, seq, time, key, at);
        ArrivedCount++;
        return false;
    }

    /// <summary>Forget everything: another map, another connection.</summary>
    public void Clear() => System.Array.Clear(_entries);

    private void Add(Side by, uint seq, double fired, long key, Vector3 at)
    {
        _entries[_next] = new Entry { By = by, Seq = seq, Fired = fired, Key = key, At = at, Time = Now };
        _next = (_next + 1) % _entries.Length;
    }

    private bool Take(Side by, double memory, uint seq, double fired, long key, Vector3 at)
    {
        int best = -1;
        bool bestExact = false;
        float bestDistance = Reach * Reach;
        for (int i = 0; i < _entries.Length; i++)
        {
            ref Entry e = ref _entries[i];
            if (e.By != by || e.Key != key || Now - e.Time > memory)
                continue;
            bool exact = e.Seq == seq;
            if (!exact && System.Math.Abs(e.Fired - fired) > PredictedShotLedger.PairWindow)
                continue;
            float distance = Vector3.DistanceSquared(e.At, at);
            if (distance > Reach * Reach || (bestExact && !exact) || (bestExact == exact && distance > bestDistance))
                continue;
            (best, bestExact, bestDistance) = (i, exact, distance);
        }
        if (best < 0)
            return false;
        _entries[best].By = Side.None;
        return true;
    }
}
