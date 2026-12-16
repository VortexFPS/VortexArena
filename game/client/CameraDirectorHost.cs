// Camera core (T77) — the Godot shell of the camera host.
//
// Design note. All decisions (which director, cut or blend, the follow target) live in the Godot-free
// VortexArena.Net.Camera.CameraDirectorCore; this node only gathers the frame's inputs from the game through
// providers, calls the core, and writes the resulting Quake-space ViewPose onto a Camera3D — the single place a
// director pose crosses into Godot axes (ViewPose.GetGodotBasis, the same right/up/-forward construction as
// FirstPersonView). One host serves every place a director can drive the view:
//
//   - a demo replay, targeting the SpectatorCamera (which feeds it mouse/move input and the F-key follow cycle);
//   - live spectating on a normal server (and a relay viewer, which is a live connection), targeting the game's
//     own first-person camera while `cl_camera_director` names a director and the local client is observing.
//
// It is its own node, after NetGame in the tree, so it processes after NetGame._Process has advanced the render
// clock and the client entity table for the frame, and its cost shows as its own profiler line ("camhost",
// registered in FrameProfiler.TopLevelNodeScopes) instead of hiding in ng.process.
using System;
using Godot;
using VortexArena.Common.Diagnostics;
using VortexArena.Net.Camera;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Client;

/// <summary>
/// [T77] Owns the active <see cref="ICameraDirector"/> (through <see cref="CameraDirectorCore"/>), applies its
/// <see cref="ViewPose"/> to <see cref="Target"/>, and exposes the presented pose in Quake space.
/// </summary>
public sealed partial class CameraDirectorHost : Node
{
    /// <summary>Profiler scope name (registered in FrameProfiler.TopLevelNodeScopes).</summary>
    public const string ProfScope = "camhost";

    /// <summary>Seconds a director switch or a host-picked follow change glides over (the old spectator glide,
    /// exp rate 12/s, was ~95% there in 0.25 s).</summary>
    public const float SwitchBlendSeconds = 0.3f;

    /// <summary>The decision core. Exposed for the command surface and tests of the wiring.</summary>
    public CameraDirectorCore Core { get; } = new();

    /// <summary>The camera the pose is written to. Null = the host evaluates nothing.</summary>
    public Camera3D? Target { get; set; }

    /// <summary>Where entities are (null = an empty world).</summary>
    public IEntitySampler? Sampler { get; set; }

    /// <summary>The static world (null = no collision, no PVS).</summary>
    public IWorldQuery? World { get; set; }

    /// <summary>The render clock the sampler interpolates at (NetGame._renderClock).</summary>
    public Func<double>? Clock { get; set; }

    /// <summary>This frame's camera input (null = none).</summary>
    public Func<CameraInput>? InputSource { get; set; }

    /// <summary>
    /// The director the game wants this frame, or null/empty for "none — the game's own camera path is in
    /// charge". Polled every frame, so a cvar change or a gate (stop spectating) takes effect on the next frame.
    /// </summary>
    public Func<string?>? DesiredDirector { get; set; }

    /// <summary>An externally decided follow target (the live server's spectatee). Non-zero overrides
    /// <see cref="CameraDirectorCore.FollowedId"/>; zero leaves the host's own choice alone.</summary>
    public Func<int>? ExternalFollowId { get; set; }

    /// <summary>The fov (horizontal, 4:3 — the <c>fov</c> cvar unit) for a pose without one. Null = leave the
    /// camera's own fov untouched (the replay camera has always kept the Camera3D default).</summary>
    public Func<float>? DefaultFov { get; set; }

    /// <summary>
    /// When the active director has no opinion (e.g. Follow with nobody to follow), stop driving so the game's own
    /// camera path takes the view back — the live seam wants this. False (the replay) holds the last pose instead,
    /// because a replay has no other camera to fall back to.
    /// </summary>
    public bool ReleaseWhenIdle { get; set; }

    /// <summary>True when the last frame wrote a director pose onto <see cref="Target"/>. NetGame reads it to skip
    /// its own first-person camera placement on the next frame (the live seam).</summary>
    public bool DrivingCamera { get; private set; }

    /// <summary>Raised when <see cref="DrivingCamera"/> flips (the live seam re-shows the spectatee's body).</summary>
    public event Action<bool>? DrivingChanged;

    /// <summary>Unknown names already reported, so a typo in the cvar warns once instead of every frame.</summary>
    private string? _warnedUnknown;

    /// <summary>
    /// The presented pose in Quake space. Setting it places the camera from outside (console, mod, campath jump):
    /// the active director is re-entered from there and the frame counts as a cut.
    /// </summary>
    public ViewPose? PoseQuake
    {
        get => Core.Pose;
        set
        {
            if (value is not { } pose)
                return;
            Core.SetPose(pose, BuildContext(0f, pollInput: false));
            if (Target is not null && DrivingCamera)
                Apply(Target, pose, DefaultFov?.Invoke());
        }
    }

    /// <summary>Build the director context for this frame from the providers. <paramref name="pollInput"/> false
    /// leaves the input source alone (it drains accumulated mouse motion, which belongs to the frame's update).</summary>
    public CameraContext BuildContext(float dt, bool pollInput = true)
    {
        int external = ExternalFollowId?.Invoke() ?? 0;
        if (external != 0 && external != Core.FollowedId)
        {
            Core.FollowedId = external;
            Core.StartBlend(SwitchBlendSeconds);
        }
        return new CameraContext(
            Clock?.Invoke() ?? 0.0,
            dt,
            Sampler ?? EmptyEntitySampler.Instance,
            World ?? NoWorld,
            Core.FollowedId,
            pollInput ? InputSource?.Invoke() ?? CameraInput.None : CameraInput.None);
    }

    private static readonly IWorldQuery NoWorld = new TraceWorldQuery(static () => null);

    /// <summary>Pick a new follow target the way the host chooses (F in a replay): glide to it.</summary>
    public void SetFollowTarget(int id)
    {
        if (id == Core.FollowedId)
            return;
        Core.FollowedId = id;
        Core.StartBlend(SwitchBlendSeconds);
    }

    public override void _Process(double delta)
    {
        using var _prof = Prof.Sample(ProfScope);
        float dt = (float)delta;

        Camera3D? cam = Target;
        string? desired = cam is not null && GodotObject.IsInstanceValid(cam) ? DesiredDirector?.Invoke() : null;
        if (string.IsNullOrEmpty(desired) || !Core.TryGet(desired, out _))
        {
            if (!string.IsNullOrEmpty(desired) && desired != _warnedUnknown)
            {
                _warnedUnknown = desired;
                GD.PrintErr($"[camera] unknown camera director '{desired}' (camera_director list)");
            }
            if (Core.Active is not null)
                Core.Deactivate();
            SetDriving(false);
            return;
        }
        _warnedUnknown = null;

        CameraContext ctx = BuildContext(dt);
        if (Core.Active?.Name != desired)
        {
            // Taking the camera over from the game (first frame, or the live gate re-opened): start from what is
            // on screen, so free fly continues from the first-person view rather than from a stale pose. That is a
            // cut. Switching between two directors while already driving glides instead.
            bool fromGame = !DrivingCamera;
            if (fromGame)
                Core.SeedPose(ReadPose(cam!));
            Core.Activate(desired, fromGame ? CameraTransition.Cut : CameraTransition.Blend(SwitchBlendSeconds), ctx);
        }

        ViewPose? pose = Core.Update(ctx);
        if (pose is null || (ReleaseWhenIdle && !Core.LastProduced && !Core.Blending))
        {
            SetDriving(false);
            return;
        }
        if (!DrivingCamera)
            Core.NotifyExternalCut(); // the view jumps from the game's camera to the director's
        Apply(cam!, pose.Value, DefaultFov?.Invoke());
        SetDriving(true);
    }

    private void SetDriving(bool driving)
    {
        if (DrivingCamera == driving)
            return;
        DrivingCamera = driving;
        DrivingChanged?.Invoke(driving);
    }

    /// <summary>Write a Quake-space pose onto a Godot camera (position, basis, and fov when known).</summary>
    public static void Apply(Camera3D cam, in ViewPose pose, float? defaultFov)
    {
        pose.GetGodotBasis(out NVec3 x, out NVec3 y, out NVec3 z);
        cam.GlobalTransform = new Transform3D(
            new Basis(new Vector3(x.X, x.Y, x.Z), new Vector3(y.X, y.Y, y.Z), new Vector3(z.X, z.Y, z.Z)),
            ToGodot(pose.GodotOrigin));
        float fov = pose.HasFov ? pose.Fov : defaultFov ?? 0f;
        if (fov >= 1f)
            cam.Fov = ViewPose.VerticalFov(fov);
    }

    /// <summary>Read a camera's current transform back as a Quake-space pose (no fov: "use the viewer's").</summary>
    public static ViewPose ReadPose(Camera3D cam)
    {
        Transform3D t = cam.GlobalTransform;
        return ViewPose.FromGodot(ToNumerics(t.Origin), ToNumerics(t.Basis.X), ToNumerics(t.Basis.Y),
            ToNumerics(t.Basis.Z));
    }

    private static Vector3 ToGodot(NVec3 v) => new(v.X, v.Y, v.Z);
    private static NVec3 ToNumerics(Vector3 v) => new(v.X, v.Y, v.Z);
}
