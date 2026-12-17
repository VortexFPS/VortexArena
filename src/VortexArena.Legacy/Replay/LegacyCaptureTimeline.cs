using VortexArena.Net.Capture;

namespace VortexArena.Legacy.Replay;

/// <summary>
/// [T65 x T75] The video capture's <see cref="ICaptureTimeline"/> over a legacy <c>.dem</c> playback: the capture drive
/// (<see cref="CaptureDrivePlan"/>) moves the recording in exact frame steps and the frame clock never does.
///
/// Two stages:
/// <list type="bullet">
///   <item>Before the plan's seek the recording plays on the game's frame clock (a render child's is the movie's,
///   1/fps a frame), however the plan "holds" it: a paused DarkPlaces playback reads nothing, not even the level's
///   signon, so holding it would never let the level load. Nothing it does there reaches the clip, because…</item>
///   <item>…the seek starts the recording again (<see cref="LegacyDemoTimeline.Seek(double, bool)"/>), and from then
///   on the session stays paused underneath: the game frame's own <c>BeginFrame</c>/<c>ReadDemo</c> move nothing, the
///   plan's "playing" is this adapter's flag, and only <see cref="AdvanceTo"/> moves the recording. A paused session
///   still counts the program's real time (its <c>gettime</c> offset) by the frame's length.</item>
/// </list>
/// </summary>
public sealed class LegacyCaptureTimeline : ICaptureTimeline
{
    private readonly LegacyDemoTimeline _timeline;
    private bool _paused = true;

    public LegacyCaptureTimeline(LegacyDemoTimeline timeline) => _timeline = timeline;

    /// <summary>True once the plan has sought: from then on the session is driven only by <see cref="AdvanceTo"/>.</summary>
    public bool Engaged { get; private set; }

    public double Time => _timeline.Time;
    public double Duration => _timeline.Duration;

    /// <summary>The plan's pause: whether <see cref="AdvanceTo"/> moves anything. Once engaged the session itself
    /// stays paused; before, the recording plays on to load the level (see the class note).</summary>
    public bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (Engaged) _timeline.Paused = true;
        }
    }

    /// <summary>A seek that always starts the recording again (with the timeline's warm-up): what the client program
    /// holds at the target is then the recording's alone, not what the frames before the seek did.</summary>
    public bool Seek(double seconds)
    {
        bool ok = _timeline.Seek(seconds, restart: true);
        if (ok) Engaged = true;
        if (Engaged) _timeline.Paused = true;
        return ok;
    }

    /// <summary>A capture plays at the recording's own rate: the plan only ever asks for 1, and any other rate is
    /// kept out (the timeline's rate scales the session's clock).</summary>
    public void SetSpeed(float speed)
    {
        if (speed > 0f && float.IsFinite(speed))
            _timeline.SetSpeed(1f);
        if (Engaged) _timeline.Paused = true;
    }

    public void AdvanceTo(double seconds)
    {
        if (_paused || !Engaged) return;
        _timeline.AdvanceTo(seconds);
        _timeline.Paused = true;
    }

    /// <summary>Whether the recording's effects (particles, lights) stand still this frame: they run with the
    /// capture's playing, not with the paused session underneath.</summary>
    public bool EffectsFrozen => Engaged ? _paused || _timeline.EndReached : _timeline.Paused || _timeline.EndReached;
}
