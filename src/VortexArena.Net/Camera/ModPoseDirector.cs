// [T75] The host-owned "mod" camera director: the WASM mod camera API's camera_set_pose lands here
// (planning/specs/demo-replay-and-spectator.md §8, "WASM mod camera API", owner approval 2026-12-17).
//
// Design note. A mod never implements ICameraDirector itself: a guest cannot be called from inside the camera
// host's frame (the sandbox is not re-entrant, and a director runs on the host's schedule, not the mod's). Instead
// the mod hands the HOST a pose once per rendered frame and this director presents the last one it was given. That
// keeps the mod's reach to "put the view here", which is exactly what the owner approved: no sampler, no world
// queries, no follow target. Everything that decides whether the mod may do that (the gate, the rate, NaN, the map
// bounds) runs before a pose gets here, in VortexArena.Modding.ModPresentationControl.
using System;

namespace VortexArena.Net.Camera;

/// <summary>
/// [T75] Presents the last pose a mod set. NOT time-pure: what it returns depends on what the mod pushed last (and on
/// the pose it entered from), not on the time it is asked about, and evaluating it consumes a pending cut. So a
/// script's Director shot and a deterministic capture both refuse it (they trust <see cref="IsTimePure"/>); a seek
/// still cannot make it drift, because it holds no timeline state.
/// </summary>
public sealed class ModPoseDirector : ICameraDirector
{
    /// <summary>The registered name. Reserved: a mod cannot request it by name (it sets a pose instead).</summary>
    public const string DirectorName = "mod";

    private ViewPose? _pose;
    private bool _cutPending;

    public string Name => DirectorName;

    public bool IsTimePure => false;

    public bool IsFirstPerson => false;

    public bool WantsCut { get; private set; }

    /// <summary>True once a pose has been presented since the last <see cref="Clear"/>.</summary>
    public bool HasPose => _pose is not null;

    /// <summary>The pose the mod set last (null = none yet, or cleared).</summary>
    public ViewPose? Pose => _pose;

    /// <summary>
    /// Hold <paramref name="pose"/> from the next frame on. <paramref name="cut"/> = the mod asked for no blend, so the
    /// host must not glide into it (a <see cref="WantsCut"/> on the next evaluation, which also cancels a host blend).
    /// </summary>
    public void Present(ViewPose pose, bool cut)
    {
        _pose = pose;
        _cutPending |= cut;
    }

    /// <summary>Forget the pose (the mod released the camera or stopped).</summary>
    public void Clear()
    {
        _pose = null;
        _cutPending = false;
        WantsCut = false;
    }

    public void Enter(in CameraContext ctx, ViewPose? from)
    {
        // Until the mod's first pose arrives, hold what was on screen rather than snapping to the origin.
        _pose ??= from;
        WantsCut = false;
    }

    public void Exit() => WantsCut = false;

    public void OnTimelineDiscontinuity()
    {
        // Nothing to do: the pose is the mod's, not a function of the timeline.
    }

    public ViewPose? Evaluate(in CameraContext ctx)
    {
        WantsCut = _cutPending;
        _cutPending = false;
        return _pose;
    }
}
