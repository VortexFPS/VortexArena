// [T81] The camera override of a legacy .dem playback: a camera director (LegacyCameraOverride, Godot-free) replaces
// the client program's view at the one place the view becomes the camera, RenderScene. The program keeps computing
// its own view (it culls and predicts from it, and a director that takes over starts there); only what is drawn
// and heard moves. Owner decision 2026-12-16: the HUD and the viewmodel belong to the recorded player's eye and are
// hidden while a director drives; the recorded player's own body (RF_EXTERNALMODEL, hidden in first person) is
// shown, since the camera is no longer inside it.
using System;
using Godot;
using VortexArena.Legacy.Replay;
using VortexArena.Net.Camera;
using VortexArena.QuakeC;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Legacy;

public sealed partial class GodotLegacyPresentation
{
    /// <summary>
    /// [T81] Asked in RenderScene with the program's view for the frame; a pose replaces it, null keeps it. Set by
    /// the owner for a recording (LegacyGame.Replay.cs); null (the default) costs nothing.
    /// </summary>
    public Func<ViewPose, ViewPose?>? CameraOverride { get; set; }

    /// <summary>
    /// [T81] Set by the owner before the program draws: a director drives this frame's camera. The entities the
    /// program adds read it (they are added before RenderScene, where the pose is asked for), so it is the
    /// director's state from the frame before - a switch shows or hides the viewmodel one frame late.
    /// </summary>
    public bool CameraDriven { get; set; }

    /// <summary>True when the last RenderScene drew a director's pose instead of the program's view.</summary>
    public bool CameraOverridden { get; private set; }

    // RenderScene: the program's view, or the director's pose in its place.
    private void ResolveView(out QcVector origin, out QcVector angles, out float verticalFov)
    {
        origin = View.Origin;
        angles = View.Angles;
        verticalFov = View.VerticalFovDegrees;
        CameraOverridden = false;
        if (CameraOverride is not { } director || !Finite(origin) || !Finite(angles)) return;
        ViewPose program = new(new NVec3(origin.X, origin.Y, origin.Z), new NVec3(angles.X, angles.Y, angles.Z));
        if (director(program) is not { } pose || !Finite(pose.Origin) || !Finite(pose.Angles)) return;
        origin = new QcVector(pose.Origin.X, pose.Origin.Y, pose.Origin.Z);
        angles = new QcVector(pose.Angles.X, pose.Angles.Y, pose.Angles.Z);
        if (pose.Fov > 0f && float.IsFinite(pose.Fov))
        {
            // ViewPose.Fov is horizontal at the 4:3 reference (the fov cvar's unit); the camera takes a vertical one.
            double half = Math.Clamp(pose.Fov, 1f, 179f) * Math.PI / 360.0;
            verticalFov = (float)(2.0 * Math.Atan(Math.Tan(half) * 0.75) * 180.0 / Math.PI);
        }
        CameraOverridden = true;
    }

    /// <summary>
    /// [T81] The replay timeline jumped (a seek or a backward step; legacy-timeline spec §19): what belongs to the
    /// instant left behind goes - the particles, decals and lights in flight, and every sound still playing on an
    /// entity. Map ambience (static sounds) and local sounds stay: they belong to every instant. A restarted
    /// playback has also begun its level again (BeginLevel stops everything, statics included, and the recording's
    /// signon starts the statics again).
    /// </summary>
    public void ClearTransients()
    {
        _effects.ClearTransients();
        if (_dpSound)
        {
            _dpAudio?.Sound.StopGameSounds();
            return;
        }
        foreach (Voice voice in _voices)
        {
            if (!voice.InUse || voice.Static) continue;
            voice.Player.Stop();
            voice.InUse = false;
            voice.Loop = false;
        }
    }

    // Which render flag hides an entity in the drawn view: the viewmodel while a director drives, else the
    // first-person body (RF_EXTERNALMODEL: "in mirrors but not in the normal view").
    private int HiddenInViewFlag => LegacyCameraView.HiddenInViewFlag(CameraDriven);
}
