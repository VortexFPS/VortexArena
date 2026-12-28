using System;
using System.Collections.Generic;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T76] Drives a <see cref="ReplayTriggerSchedule"/> from an <see cref="IReplayTimeline"/>, once per host frame,
/// AFTER the frame's advance. The host loop is "console commands (a seek) → Advance(dt) → poll", so by the time the
/// poll sees a new discontinuity generation the playhead is already a frame past the jump target. Measuring from
/// the playhead would lose every trigger in [target, target + dt × speed] — the first trigger of a scripted loop.
/// This listens to <see cref="IReplayTimeline.Discontinuity"/> to learn the target, so the schedule can re-arm from
/// it and fire what the frame's play crossed after it. Godot-free so the exact game sequence is unit-tested.
/// </summary>
public sealed class ReplayTriggerDriver : IDisposable
{
    private readonly ReplayTriggerSchedule _schedule;
    private readonly IReplayTimeline _timeline;
    private double _previous;
    private bool _jumped;
    private double _rearmFrom = double.PositiveInfinity;
    private double _resumeFrom = double.NaN;

    public ReplayTriggerDriver(ReplayTriggerSchedule schedule, IReplayTimeline timeline)
    {
        _schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
        _timeline = timeline ?? throw new ArgumentNullException(nameof(timeline));
        _previous = timeline.Time;
        timeline.Discontinuity += OnDiscontinuity;
    }

    private void OnDiscontinuity(ReplayDiscontinuity d)
    {
        // Raised on the thread that caused it; replay hosts are single-threaded, so that is the poll's thread too.
        _jumped = true;
        if (double.IsFinite(d.ToSeconds))
        {
            _rearmFrom = Math.Min(_rearmFrom, d.ToSeconds);
            _resumeFrom = d.ToSeconds;
        }
    }

    /// <summary>Append the commands whose instants the playhead crossed since the last poll to
    /// <paramref name="fire"/>, in order. Run them after this returns: a command that seeks is then seen as a jump by
    /// the next poll instead of re-entering the schedule mid-walk.</summary>
    public void Poll(List<string> fire)
    {
        double now = _timeline.Time;
        if (_jumped)
        {
            _schedule.UpdateAfterJump(_rearmFrom, _resumeFrom, now, fire);
            _jumped = false;
            _rearmFrom = double.PositiveInfinity;
            _resumeFrom = double.NaN;
        }
        else
        {
            _schedule.Update(_previous, now, jumped: false, fire);
        }
        _previous = now;
    }

    public void Dispose() => _timeline.Discontinuity -= OnDiscontinuity;
}
