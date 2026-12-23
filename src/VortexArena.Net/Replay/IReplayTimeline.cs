using System;

namespace VortexArena.Net.Replay;

/// <summary>
/// Why the playhead stopped being continuous ([T76], planning/specs/demo-replay-and-spectator.md §7). Every kind
/// clears client transients; they differ in whether the camera cuts and whether persistent presentation (kill feed,
/// centerprints) is rebuilt — see <see cref="ReplayDiscontinuityPolicy"/>.
/// </summary>
public enum ReplayDiscontinuityKind : byte
{
    /// <summary>An instant jump (<c>demo_seek</c>, the scrub bar, a bookmark). Clients snap; the camera cuts.</summary>
    Seek = 1,

    /// <summary>A backward single-step (<c>demo_step -n</c>). Treated like a seek for presentation: frame-stepping
    /// is for inspecting one exact instant, so the picture must be exact too.</summary>
    Step = 2,

    /// <summary>Smooth rewind (negative speed) began. Transients from "the future" are cleared once; nothing is
    /// rebuilt while the playhead keeps moving backwards (events never fire backwards, §7).</summary>
    RewindStart = 3,

    /// <summary>Smooth rewind ended (speed went positive, playback paused, or the start was reached). Presentation
    /// is rebuilt for the instant the playhead settled on, so it matches what first playback showed there.</summary>
    RewindSettle = 4,
}

/// <summary>One playhead discontinuity: its kind, a monotonically increasing generation (so a consumer that polls
/// can tell "something jumped since I last looked"), and the playhead before and after, in timeline seconds.</summary>
public readonly record struct ReplayDiscontinuity(ReplayDiscontinuityKind Kind, int Generation, double FromSeconds,
    double ToSeconds);

/// <summary>
/// [T76] What a replay viewer can do to time, independent of where the timeline comes from. <c>DemoPlayback</c>
/// (native <c>.xgd</c>) implements it now; the relay DVR (T80) and the legacy DarkPlaces <c>.dem</c> timeline (T81)
/// implement it later, so nothing here may assume a file format, a keyframe index or a tick rate beyond
/// <see cref="TickSeconds"/>. Console commands (<c>demo_seek/speed/step/time/at</c>), the control bar and camera
/// scripts talk to this interface only.
///
/// Times are seconds from the start of the timeline. The two-clock model applies (spec §3): the timeline advances
/// by host real time × <see cref="Speed"/>; pause freezes the timeline, never the host.
/// </summary>
public interface IReplayTimeline
{
    /// <summary>The playhead, seconds from the start (exact; UI may round).</summary>
    double Time { get; }

    /// <summary>Timeline length in seconds. A live/growing timeline (relay DVR) reports what is buffered so far.</summary>
    double Duration { get; }

    /// <summary>The playhead rate. Negative = smooth rewind. Never 0 (see <see cref="SetSpeed"/>).</summary>
    float Speed { get; }

    /// <summary>Playhead frozen. Setting it while rewinding settles the rewind (a
    /// <see cref="ReplayDiscontinuityKind.RewindSettle"/> discontinuity).</summary>
    bool Paused { get; set; }

    /// <summary>The playhead is holding on the last available instant.</summary>
    bool EndReached { get; }

    /// <summary>Seconds per recorded tick: the unit of <see cref="Step"/>.</summary>
    double TickSeconds { get; }

    /// <summary>Count of discontinuities so far. Increments exactly once per <see cref="Discontinuity"/>.</summary>
    int DiscontinuityGeneration { get; }

    /// <summary>Raised after each discontinuity, outside any internal lock, on the thread that caused it.</summary>
    event Action<ReplayDiscontinuity>? Discontinuity;

    /// <summary>Jump to <paramref name="seconds"/> (clamped to [0, <see cref="Duration"/>]). Returns false, and leaves
    /// the playhead where it was, for a non-finite target or when the timeline cannot reach any instant.</summary>
    bool Seek(double seconds);

    /// <summary>Pause, then move exactly <paramref name="ticks"/> recorded ticks from the nearest tick boundary.
    /// Forward steps play through (their events fire, as in forward play); backward steps are a
    /// <see cref="ReplayDiscontinuityKind.Step"/> discontinuity. 0 only pauses. Returns false when nothing moved.</summary>
    bool Step(int ticks);

    /// <summary>Set the rate. Negative rewinds smoothly; the magnitude is clamped by the implementation. 0 pauses
    /// and keeps the previous rate (so "speed 0, then unpause" resumes as before); NaN is ignored.</summary>
    void SetSpeed(float speed);
}

/// <summary>The per-kind presentation rules every timeline consumer applies the same way (client, relay viewer).</summary>
public static class ReplayDiscontinuityPolicy
{
    /// <summary>Every discontinuity clears particles, decals, gibs, casings, beams, one-shot sounds, feeds and
    /// queued announcements: none of them belongs to the new instant.</summary>
    public static bool ClearsTransients(ReplayDiscontinuityKind kind) => kind is ReplayDiscontinuityKind.Seek
        or ReplayDiscontinuityKind.Step or ReplayDiscontinuityKind.RewindStart or ReplayDiscontinuityKind.RewindSettle;

    /// <summary>Seek and step land somewhere new in one frame, so the spectator camera snaps rather than gliding
    /// through walls to its target. Smooth rewind moves the scene continuously, so the camera keeps following.</summary>
    public static bool CutsCamera(ReplayDiscontinuityKind kind)
        => kind is ReplayDiscontinuityKind.Seek or ReplayDiscontinuityKind.Step;

    /// <summary>Rebuild persistent presentation (kill feed, centerprints) for the instant the playhead lands on.
    /// Not at the start of a rewind: the playhead is still moving and anything rebuilt would be wrong a frame later.</summary>
    public static bool RebuildsPresentation(ReplayDiscontinuityKind kind) => kind is ReplayDiscontinuityKind.Seek
        or ReplayDiscontinuityKind.Step or ReplayDiscontinuityKind.RewindSettle;

    /// <summary>
    /// Whether a client acts on a received discontinuity marker at all. A marker wipes the viewer's particles,
    /// decals, sounds, kill feed and centerprints and may carry up to <see cref="ReplayDiscontinuityWire.MaxRecordBytes"/>
    /// of backdated notifications, so accepting it from any server would hand every live-play server a way to blank
    /// a player's HUD every tick. It is accepted only when this process is hosting the replay it is watching
    /// (<paramref name="hostsReplay"/>), or when the server has announced a replay/relay session
    /// (<paramref name="serverAnnouncedReplay"/>: the accept's replay flag, T80 F2, which a demo replay host or a relay
    /// sets and a live-play server never does). The same flag classifies a mod's viewer as a relay viewer
    /// (ModViewContextRules.IsRelayViewer).
    /// </summary>
    public static bool ViewerAcceptsMarkers(bool hostsReplay, bool serverAnnouncedReplay)
        => hostsReplay || serverAnnouncedReplay;
}
