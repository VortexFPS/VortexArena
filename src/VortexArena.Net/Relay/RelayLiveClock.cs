using System;

namespace VortexArena.Net.Relay;

/// <summary>
/// [T80 F2] The relay's shared live playhead (spec §18.4): upstream server time minus the delay, advanced on the
/// relay's own real-time clock (the §3 two-clock model with the speed fixed at 1).
///
/// <list type="bullet">
///   <item><b>Never backwards, never a jump.</b> A LONGER delay holds the playhead until the stream has moved on far
///   enough (viewers see a pause, never a rewind). A SHORTER delay drains: the playhead runs faster than real time
///   until it reaches the new target. A jump would cut every viewer's picture and leak, all at once, everything that
///   happened in the skipped span.</item>
///   <item><b>Drift.</b> The match server and the relay keep time on different clocks, and frames arrive in bursts.
///   The playhead runs at real time while it is within <see cref="Tolerance"/> of its target and is clamped at the
///   target, so a late burst holds it rather than letting it run ahead; behind by more, it speeds up by
///   <see cref="DriftRate"/> (2%, not visible), or by the operator's <see cref="CatchupRate"/> when that is faster.
///   Without the 2%, a relay whose clock runs a little slow would let the delay creep up by seconds an hour.</item>
///   <item><b>Zero delay is legal.</b> The playhead then tracks the newest frame.</item>
///   <item><b>Gaps are stepped over.</b> After a link blip the stream resumes with a hole in server time. Playing the
///   hole at real time would show a frozen picture for as long as the blip lasted and leave the delay that much too
///   long for a very long time (the drift rate drains it at 2%). The hole holds no frames, so jumping the playhead
///   across it (<see cref="SkipGap"/>) shows nothing early and skips nothing a viewer could have seen.</item>
/// </list>
/// Pure and deterministic (time comes in as arguments) so the delay rules are unit-tested.
/// </summary>
public sealed class RelayLiveClock
{
    /// <summary>How far behind its target the playhead may sit before it speeds up (seconds).</summary>
    public const double Tolerance = 0.25;

    /// <summary>The always-on drift correction rate: 2% faster than real time, below what a viewer notices.</summary>
    public const double DriftRate = 1.02;

    /// <summary>The fastest an operator may let the playhead drain a shortened delay (<c>sv_relay_catchup</c>).</summary>
    public const double MaxCatchupRate = 1.25;

    private double _delay;
    private double _catchup = 1.0;
    private double _elapsedAfterEnd;

    /// <summary>The shared clock's actual mode for attached viewers. Speed stays nonzero while held.</summary>
    public bool Held { get; private set; }
    public float Speed { get; private set; } = 1f;

    /// <summary>Only after finalization does wall time age the remaining delay. An interrupted feed still holds.</summary>
    internal void SetTailAge(double seconds) => _elapsedAfterEnd = seconds;

    private double Target(double newestServerTime) => newestServerTime - Math.Max(0, _delay - _elapsedAfterEnd);

    /// <summary>Do not skip the opening of a queued match that is already due when the previous map hands off.</summary>
    internal void StartQueued(double origin, double newest)
    {
        if (Target(newest) >= origin)
            Playhead = origin;
    }

    /// <summary>The playhead in upstream server time, or NaN until the stream is at least one delay old.</summary>
    public double Playhead { get; private set; } = double.NaN;

    /// <summary>The delay the playhead is converging on (seconds). Set from the stream's config.</summary>
    public double Delay
    {
        get => _delay;
        set => _delay = double.IsFinite(value) ? Math.Clamp(value, 0.0, RelayProtocol.MaxDelaySeconds) : _delay;
    }

    /// <summary>The operator's catch-up rate for a shortened delay, clamped to [1, <see cref="MaxCatchupRate"/>]. 1
    /// means "drain at the drift rate only" (a 30 s cut then takes about 25 minutes, invisibly).</summary>
    public double CatchupRate
    {
        get => _catchup;
        set => _catchup = double.IsFinite(value) ? Math.Clamp(value, 1.0, MaxCatchupRate) : _catchup;
    }

    /// <summary>The delay actually in effect right now: the newest frame's time minus the playhead.</summary>
    public double EffectiveDelay(double newestServerTime)
        => double.IsNaN(Playhead) ? Delay : Math.Max(0.0, newestServerTime - Playhead);

    /// <summary>True while a shortened delay is still draining (the playhead is behind its target).</summary>
    public bool Draining(double newestServerTime)
        => !double.IsNaN(Playhead) && Target(newestServerTime) - Playhead > Tolerance;

    /// <summary>A hole in the feed longer than this (seconds of server time with no frame) is stepped over rather than
    /// played. Far above a tick (a live match sends a frame every tick), far below any blip worth noticing.</summary>
    public const double GapSkipSeconds = 1.0;

    /// <summary>
    /// Step over an empty stretch of the feed: when the next frame after the playhead (<paramref name="nextFrameTime"/>,
    /// from the buffer) is more than <see cref="GapSkipSeconds"/> ahead, move the playhead up to it, but never past the
    /// delayed target. Returns true when it moved. Nothing lies between the old and new playhead, so no frame, event or
    /// marker is skipped or shown early.
    /// </summary>
    public bool SkipGap(double nextFrameTime, double newestServerTime)
    {
        if (double.IsNaN(Playhead) || !double.IsFinite(nextFrameTime) || !double.IsFinite(newestServerTime))
            return false;
        if (nextFrameTime - Playhead <= GapSkipSeconds)
            return false;
        double to = Math.Min(nextFrameTime, Target(newestServerTime));
        if (to <= Playhead)
            return false;
        Playhead = to;
        return true;
    }

    /// <summary>
    /// Advance by <paramref name="realDelta"/> seconds of relay time, given the stream's first and newest frame times.
    /// Returns the new playhead (NaN while the stream is younger than the delay: nothing may be shown yet).
    /// </summary>
    public double Advance(double realDelta, double originServerTime, double newestServerTime)
    {
        if (!double.IsFinite(originServerTime) || !double.IsFinite(newestServerTime))
            return Playhead;
        double target = Target(newestServerTime);
        if (double.IsNaN(Playhead))
        {
            // The stream must be at least one delay old before anything is shown; showing the first keyframe early
            // would show the match `delay` seconds ahead of the rule.
            if (target < originServerTime)
                return Playhead;
            Playhead = target;
            return Playhead;
        }
        if (!double.IsFinite(realDelta) || realDelta <= 0.0)
            return Playhead;
        double behind = target - Playhead;
        double rate = behind > Tolerance ? Math.Max(DriftRate, _catchup) : 1.0;
        Speed = (float)rate;
        Held = behind <= 0;
        double next = Math.Min(Playhead + realDelta * rate, target);
        if (next > Playhead)
            Playhead = next; // a longer delay (target behind us) holds; never backwards
        return Playhead;
    }
}
