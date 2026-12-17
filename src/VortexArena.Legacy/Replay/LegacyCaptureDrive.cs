using VortexArena.Net.Capture;

namespace VortexArena.Legacy.Replay;

/// <summary>[T65 x T75] What the capture camera does on a step of a <c>.dem</c> capture (<see cref="LegacyCaptureDrive.CameraStep"/>).</summary>
public enum LegacyCaptureCameraStep
{
    /// <summary>Nothing: the camera keeps going.</summary>
    None,
    /// <summary>Set the capture's camera up (pin the director, load a script, place a free fly) and start it cold.</summary>
    Apply,
    /// <summary>The camera is already set up (since the rehearsal's seek): start it cold again, on the clip's seek.</summary>
    ColdStart,
}

/// <summary>
/// [T65 x T75] The decisions a <c>.dem</c> render child (game/legacy/LegacyGame.Capture.cs) makes around each
/// <see cref="CaptureDrivePlan.Step"/>, Godot-free so the tests drive the same ones.
/// <list type="bullet">
///   <item><see cref="BeforeStep"/>: once the first level is up, position the recording on the clip's level.</item>
///   <item><see cref="AfterStep"/>: when the rehearsal ends, position it there again. The rehearsal plays the clip
///   through, so a clip that crosses a level change leaves the NEXT level loaded; without this the real seek's restart
///   would load the clip's level inside the seek (LegacyRestartWorldKeeper keeps only the shown map) and the clip
///   would start on models and pipelines still being built. Positioned again, the clip's level loads here and the
///   plan's warm-up waits for it to settle before the seek, which then keeps it.</item>
///   <item><see cref="CameraStep"/>: the camera is set up the first time the plan seeks (the rehearsal's seek, so
///   the rehearsal looks through the capture's camera and loads what it shows) and started cold again on the clip's
///   own seek: whatever the action cameras flooded during the rehearsal and the machine-dependent number of warm-up
///   frames after it must not reach the clip (LegacyCameraOverride.BeginCapture).</item>
/// </list>
/// </summary>
public static class LegacyCaptureDrive
{
    /// <summary>Before the plan's step. Returns the readiness to step with: false on the step that positioned (the
    /// level it lands in may be loading).</summary>
    public static bool BeforeStep(CaptureDrivePlan plan, LegacyCaptureTimeline timeline, bool ready)
    {
        if (!ready || timeline.Positioned || timeline.Engaged || plan.Phase != CapturePhase.WaitingForReplay)
            return ready;
        timeline.Position(plan.SeekTarget);
        return false;
    }

    /// <summary>After the plan's step. True when it put the recording back on the clip's start (the rehearsal ended).</summary>
    public static bool AfterStep(CaptureDrivePlan plan, LegacyCaptureTimeline timeline)
        => plan.RehearsalEndedThisStep && timeline.Position(plan.SeekTarget);

    /// <summary>After the plan's step (and <see cref="AfterStep"/>): what the capture camera does on this step.</summary>
    public static LegacyCaptureCameraStep CameraStep(CaptureDrivePlan plan, LegacyCaptureTimeline timeline, bool viewApplied)
    {
        if (!timeline.Engaged) return LegacyCaptureCameraStep.None;
        if (!viewApplied) return LegacyCaptureCameraStep.Apply;
        return plan.SeekedThisStep ? LegacyCaptureCameraStep.ColdStart : LegacyCaptureCameraStep.None;
    }
}
