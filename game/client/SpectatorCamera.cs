using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Services;
using VortexArena.Engine.Console;
using VortexArena.Net.Camera;

namespace VortexArena.Game.Client;

/// <summary>
/// [T65] The demo-replay spectator camera (planning/specs/demo-replay-and-spectator.md §8): the Camera3D that
/// replaces the first-person predicted eye while a demo plays back. Purely client-side view selection over the
/// networked entity stream — no server involvement, so every viewer chooses independently.
///
/// <para>[T77] Where the camera goes is no longer decided here. The two modes are camera directors on the shared
/// <see cref="CameraDirectorHost"/> (planning/specs/demo-replay-and-spectator.md §8 "Camera core"):</para>
/// <list type="bullet">
///   <item><b>FreeFly</b> (<see cref="FreeFlyDirector"/>) — WASD (the user's movement binds via
///         <see cref="BindTable"/>) + mouse look; Shift speeds up, the +jump/+crouch binds fly up/down.</item>
///   <item><b>Follow</b> (<see cref="FollowDirector"/>) — <c>F</c> cycles through the recorded players; the camera
///         orbits the target at a fixed chase distance, traced so it stops at walls, and mouse look picks the
///         angle; pressing <c>F</c> past the last target returns to FreeFly. A target that vanishes (a seek to before
///         its spawn) is held and re-acquired when it returns.</item>
/// </list>
/// This node is now just the replay's INPUT source and render target: it turns mouse motion, the movement binds and
/// the F key into <see cref="CameraInput"/> / follow-target picks for the host, which writes the pose back onto it.
/// It has no per-frame work of its own (the host's is profiled as <c>camhost</c>).
/// </summary>
public sealed partial class SpectatorCamera : Camera3D
{
    /// <summary>The host that drives this camera (wired by NetGame).</summary>
    public CameraDirectorHost? Host { get; set; }

    // Mouse motion accumulated since the last PollInput, in Quake degrees (pitch positive = down).
    private float _lookPitch;
    private float _lookYaw;

    private readonly List<CameraEntity> _entityScratch = new();
    private readonly List<int> _idScratch = new();

    /// <summary>
    /// The replay's director when <c>cl_camera_director</c> is empty: Follow while a target is picked, else FreeFly
    /// — the old two-mode behaviour, where the follow id alone selected the mode.
    /// </summary>
    public string DefaultDirector
        => Host is { Core.FollowedId: not 0 } ? FollowDirector.DirectorName : FreeFlyDirector.DirectorName;

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!Current)
            return;

        // Mouse look while the cursor is captured (the Shell owns Escape/menu around this, same as play).
        // Sensitivity mirrors NetGame.LookSensitivity: the live `sensitivity` cvar × the 0.025 deg/px base feel,
        // m_pitch sign = invert-Y — so the replay camera aims exactly like the game. Quake yaw grows to the LEFT
        // (same sign as the old Godot yaw) and Quake pitch grows DOWNWARD (the opposite of Godot's).
        if (@event is InputEventMouseMotion motion && Input.MouseMode == Input.MouseModeEnum.Captured)
        {
            float s = Api.Services is not null ? Api.Cvars.GetFloat("sensitivity") : 0f;
            float sens = s > 0f ? s * 0.025f : 0.15f;
            float pitchSign = Api.Services is not null && Api.Cvars.GetFloat("m_pitch") < 0f ? -1f : 1f;
            _lookYaw -= motion.Relative.X * sens;
            _lookPitch += motion.Relative.Y * sens * pitchSign;
        }

        // F: cycle the follow target (free → player 1 → player 2 → … → free).
        if (@event is InputEventKey { Pressed: true, Echo: false, PhysicalKeycode: Key.F }
            && !VortexArena.Game.Console.ConsoleState.IsOpen)
        {
            CycleFollowTarget();
            GetViewport().SetInputAsHandled();
        }
    }

    private void CycleFollowTarget()
    {
        if (Host is null)
            return;
        IEntitySampler sampler = Host.Sampler ?? EmptyEntitySampler.Instance;
        InterpolatedEntitySampler.CollectIds(sampler, CameraEntityKind.Player, _entityScratch, _idScratch);
        Host.SetFollowTarget(CameraDirectorCore.NextFollowId(_idScratch, Host.Core.FollowedId));
    }

    /// <summary>
    /// This frame's camera input (the host's <see cref="CameraDirectorHost.InputSource"/>): drains the accumulated
    /// mouse look and reads the movement binds. Movement is live only while the cursor is captured, the console is
    /// closed and the tree is not paused — the old free-fly gate.
    /// </summary>
    public CameraInput PollInput()
    {
        float pitch = _lookPitch, yaw = _lookYaw;
        _lookPitch = _lookYaw = 0f;
        if (!Current)
            return CameraInput.None;

        bool active = Input.MouseMode == Input.MouseModeEnum.Captured
                      && !VortexArena.Game.Console.ConsoleState.IsOpen && !GetTree().Paused;
        if (!active)
            return new CameraInput(pitch, yaw, 0f, 0f, 0f, false, false);

        // The user's own movement binds (BindTable.Forward/Side are the +forward/+moveleft… held states; Up is
        // +jump/+crouch — spectators fly with them, T44).
        float up = Math.Clamp(BindTable.Up, -1f, 1f);
        if (BindTable.JumpHeld)
            up = 1f;
        return new CameraInput(pitch, yaw,
            Math.Clamp(BindTable.Forward, -1f, 1f),
            Math.Clamp(BindTable.Side, -1f, 1f),
            up,
            Input.IsPhysicalKeyPressed(Key.Shift),
            true);
    }
}
