// Camera core (T77) — the Godot-free heart of the camera host: which director is active, how a switch is
// presented (cut or blend), and the shared follow target.
//
// Design note. game/client/CameraDirectorHost.cs is a thin Node shell over this class: it builds the
// CameraContext from the live client each frame, calls Update, and writes the returned pose onto a Camera3D.
// Everything with a decision in it lives here so it can be tested with a fake director (CameraDirectorCoreTests).
//
// Transitions. A switch is either a Cut (the new director's pose lands this frame) or a Blend over a duration:
// the outgoing pose is frozen at the moment of the switch and cross-faded into the incoming director's LIVE
// pose with a smoothstep ease. Freezing the outgoing side (rather than evaluating both directors) keeps the
// contract simple — a director that has been exited is never evaluated again — and is what the cinematic spec's
// Blend asks for when one side is not time-pure. A director can force a cut at any frame through WantsCut; that
// also cancels a blend in progress, because blending INTO a deliberate discontinuity smears it.
using System;
using System.Collections.Generic;

namespace VortexArena.Net.Camera;

/// <summary>[T77] How a director switch is presented.</summary>
public readonly record struct CameraTransition(bool IsBlend, float Duration)
{
    public static CameraTransition Cut => new(false, 0f);
    public static CameraTransition Blend(float seconds) => new(seconds > 0f, seconds > 0f ? seconds : 0f);
}

/// <summary>
/// [T77] Owns the registered directors and the active one, applies cut/blend transitions, tracks the shared
/// follow target and the presented pose. Not thread-safe: the main (render) thread owns it.
/// </summary>
public sealed class CameraDirectorCore
{
    private readonly Dictionary<string, ICameraDirector> _directors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();
    private ICameraDirector? _active;
    private ViewPose? _pose;

    // Blend state: the frozen pose we are fading out of, and how far through the fade we are.
    private ViewPose _blendFrom;
    private float _blendElapsed;
    private float _blendDuration;

    /// <summary>The active director, or null when the host is idle (the game's own camera path is in charge).</summary>
    public ICameraDirector? Active => _active;

    /// <summary>The pose last presented (null before the first one). The host's public Quake-space pose.</summary>
    public ViewPose? Pose => _pose;

    /// <summary>True while a Blend transition is still fading.</summary>
    public bool Blending => _blendDuration > 0f && _blendElapsed < _blendDuration;

    /// <summary>
    /// The shared follow target (0 = none). Directors read it through <see cref="CameraContext.FollowedId"/>.
    /// Survives director switches on purpose: following a player and switching to the action camera keeps the
    /// action camera on that player.
    /// </summary>
    public int FollowedId { get; set; }

    /// <summary>True when the pose presented by the last <see cref="Update"/> was a cut (switch, director
    /// WantsCut, or an explicit <see cref="SetPose"/>).</summary>
    public bool CutThisFrame { get; private set; }

    /// <summary>
    /// Raised once per cut, after the cut pose is decided. PRESENTATION ONLY: it is for things that smooth the
    /// picture across frames (a motion-blur history, an auto-exposure or camera-shake state, a HUD crossfade) and
    /// must restart when the viewpoint jumps.
    /// <para><b>Boundary (T76/T77).</b> A camera cut must never trigger the replay core's <c>ClearTransients()</c>.
    /// Particles, decals, sounds and the kill feed belong to the replay TIMELINE: they are cleared only on a
    /// timeline discontinuity (a seek or backward step, demo-replay spec §7), which the replay core detects from
    /// its own playhead. A camera cut happens with the timeline running straight on — a director switch, a follow
    /// target re-acquired after its grace, a teleporting subject, F cycling players — and wiping effects there
    /// would erase a rocket mid-flight because the viewer changed seats. The signal flows ONE way: the replay core
    /// tells the camera about a discontinuity (<see cref="NotifyTimelineDiscontinuity"/>), which may produce a cut
    /// here; nothing subscribed to this event may call back into replay state.
    /// <c>CameraCoreTests.Camera_Cut_Is_Never_Wired_To_Replay_ClearTransients</c> guards the wiring.</para>
    /// </summary>
    public event Action? Cut;

    /// <summary>
    /// The replay timeline jumped (seek / backward step): forward it to the active director
    /// (<see cref="ICameraDirector.OnTimelineDiscontinuity"/>) so it does not smooth or grace across the jump. The
    /// replay core calls this from its discontinuity handler AFTER its own <c>ClearTransients()</c>; this method
    /// never calls back into replay state. Does not itself cut: the director decides on its next evaluation (Follow
    /// cuts onto the target's new spot; free fly stays where the viewer put it).
    /// </summary>
    public void NotifyTimelineDiscontinuity() => _active?.OnTimelineDiscontinuity();

    /// <summary>
    /// True when the last <see cref="Update"/> presented a pose that sits at the followed entity's eye: the active
    /// director is first person (<see cref="ICameraDirector.IsFirstPerson"/>), produced this frame's pose, and no
    /// blend is mixing in a pose from somewhere else. During a blend from a chase into a first-person director
    /// the camera is still between the two, so the eye stays detached until the blend lands.
    /// </summary>
    public bool PresentingFirstPerson => _active is { IsFirstPerson: true } && LastProduced && !Blending;

    /// <summary>
    /// Whether the game camera is away from the viewed player's own eye this frame (the live seam's
    /// <c>NetGame.CameraDetachedFromEye</c>). While a director drives, its declaration decides
    /// (<paramref name="directorFirstPerson"/> = <see cref="PresentingFirstPerson"/>) and the game's own chase flag
    /// is ignored — it is stale, because the game's camera update is skipped on director frames. Otherwise the
    /// game's chase state (death cam, event chase, chase_active) decides, as before.
    /// </summary>
    public static bool DetachedFromEye(bool directorDriving, bool directorFirstPerson, bool gameChaseActive)
        => directorDriving ? !directorFirstPerson : gameChaseActive;

    private bool _pendingCut;

    /// <summary>True when the active director returned a pose in the last <see cref="Update"/> (false = it had no
    /// opinion and the core held the previous pose). A live host uses it to hand the view back to the game.</summary>
    public bool LastProduced { get; private set; }

    /// <summary>The last externally decided follow id <see cref="ApplyExternalFollow"/> saw (0 = none).</summary>
    private int _lastExternalFollow;

    /// <summary>
    /// Reconcile <see cref="FollowedId"/> with a follow target decided OUTSIDE the host — the live server's
    /// spectatee. A non-zero id that differs from the current one is adopted with a glide of
    /// <paramref name="blendSeconds"/>. When the external id drops back to 0 (the server stopped the follow: the
    /// viewer went back to free observing), a follow target that came from outside is cleared too, so a Follow
    /// director stops chasing a player the server no longer shows and a releasing host hands the view back. A
    /// target the host picked itself (0 externally all along — the replay's F cycle) is never touched. Returns
    /// true when <see cref="FollowedId"/> changed.
    /// </summary>
    public bool ApplyExternalFollow(int external, float blendSeconds)
    {
        int previous = _lastExternalFollow;
        _lastExternalFollow = external;
        if (external != 0)
        {
            if (external == FollowedId)
                return false;
            FollowedId = external;
            StartBlend(blendSeconds);
            return true;
        }
        if (previous != 0 && FollowedId == previous)
        {
            FollowedId = 0;
            return true;
        }
        return false;
    }

    /// <summary>
    /// The registered director to run for a requested name: <paramref name="desired"/> when it is registered,
    /// otherwise <paramref name="fallback"/> when THAT is registered, otherwise null (idle). Empty = no request.
    /// <paramref name="unknown"/> is the requested name when it was non-empty but not registered (so the host can
    /// warn) — a stale or future <c>cl_camera_director</c> value in a config must not freeze a replay camera, which
    /// has no other camera path to fall back to. Returns the REGISTERED spelling of the name.
    /// </summary>
    public string? ResolveDirector(string? desired, string? fallback, out string? unknown)
    {
        unknown = null;
        string want = desired?.Trim() ?? "";
        if (want.Length > 0)
        {
            if (_directors.TryGetValue(want, out ICameraDirector? d))
                return d.Name;
            unknown = want;
        }
        string fb = fallback?.Trim() ?? "";
        return fb.Length > 0 && _directors.TryGetValue(fb, out ICameraDirector? f) ? f.Name : null;
    }

    /// <summary>
    /// One host frame, everything but the Godot writes: run <paramref name="director"/> (a name already resolved
    /// by <see cref="ResolveDirector"/>; null = idle, which deactivates) and return the pose the host should put
    /// on screen, or null when the host should NOT drive the camera this frame (the game's own camera path keeps
    /// or takes back the view).
    /// <list type="bullet">
    /// <item>Taking the camera over from the game (<paramref name="wasDriving"/> false) seeds the core with what is
    /// on screen (<paramref name="onScreen"/>) so free fly continues from the first-person view, and is a cut.
    /// Switching between two directors while already driving glides over <paramref name="switchBlendSeconds"/>.</item>
    /// <item>With <paramref name="releaseWhenIdle"/> (the live seam) a director with no opinion and no blend in
    /// flight releases the view; without it (a replay, which has no other camera) the held pose stays up.</item>
    /// </list>
    /// </summary>
    public ViewPose? HostFrame(string? director, in CameraContext ctx, bool wasDriving, Func<ViewPose>? onScreen,
        bool releaseWhenIdle, float switchBlendSeconds)
    {
        if (string.IsNullOrEmpty(director) || !_directors.ContainsKey(director))
        {
            if (_active is not null)
                Deactivate();
            return null;
        }

        if (_active is null || !string.Equals(_active.Name, director, StringComparison.OrdinalIgnoreCase))
        {
            bool fromGame = !wasDriving;
            if (fromGame && onScreen is not null)
                SeedPose(onScreen());
            Activate(director, fromGame ? CameraTransition.Cut : CameraTransition.Blend(switchBlendSeconds), ctx);
        }

        ViewPose? pose = Update(ctx);
        if (pose is null || (releaseWhenIdle && !LastProduced && !Blending))
            return null;
        if (!wasDriving)
            NotifyExternalCut(); // the view jumps from the game's camera to the director's
        return pose;
    }

    /// <summary>
    /// Whether <paramref name="director"/> over <paramref name="sampler"/> can be evaluated at an arbitrary time
    /// with a reproducible answer — what a deterministic capture (cinematic spec §4, T75) must check before it
    /// drives one. Both halves are needed: a time-pure director over a sampler that only answers for "now" (the
    /// live interpolation window, see <see cref="IEntitySampler.IsTimeAddressable"/>) is still wrong off-now.
    /// </summary>
    public static bool CanEvaluateDeterministically(ICameraDirector director, IEntitySampler sampler)
        => director.IsTimePure && sampler.IsTimeAddressable;

    /// <summary>Register a director under its <see cref="ICameraDirector.Name"/> (replacing one of the same name).</summary>
    public void Register(ICameraDirector director)
    {
        ArgumentNullException.ThrowIfNull(director);
        if (!_directors.ContainsKey(director.Name))
            _order.Add(director.Name);
        else if (ReferenceEquals(_active, _directors[director.Name]))
        {
            _active.Exit();
            _active = null;
        }
        _directors[director.Name] = director;
    }

    /// <summary>The registered director names, in registration order.</summary>
    public IReadOnlyList<string> Names => _order;

    public bool TryGet(string name, out ICameraDirector director)
        => _directors.TryGetValue(name, out director!);

    /// <summary>
    /// Make <paramref name="name"/> the active director. Returns false (and changes nothing) for an unknown name.
    /// Re-activating the active director is a no-op. The new director's <see cref="ICameraDirector.Enter"/>
    /// receives the pose currently on screen.
    /// </summary>
    public bool Activate(string name, CameraTransition transition, in CameraContext ctx)
    {
        if (!_directors.TryGetValue(name, out ICameraDirector? next))
            return false;
        if (ReferenceEquals(next, _active))
            return true;
        _active?.Exit();
        _active = next;
        next.Enter(ctx, _pose);
        BeginTransition(transition);
        return true;
    }

    /// <summary>Stop driving the camera: exit the active director. The game's own camera path takes back over.</summary>
    public void Deactivate()
    {
        _active?.Exit();
        _active = null;
        _blendDuration = 0f;
    }

    /// <summary>
    /// Place the camera from outside (a console teleport, a mod, a campath "jump to keyframe"). Cancels any blend
    /// and re-enters the active director from the new pose, which for free fly means "continue from here" and
    /// for a follow camera means "keep this view direction". Counts as a cut.
    /// </summary>
    public void SetPose(ViewPose pose, in CameraContext ctx)
    {
        _pose = pose;
        _blendDuration = 0f;
        if (_active is not null)
        {
            _active.Exit();
            _active.Enter(ctx, pose);
        }
        _pendingCut = true;
    }

    /// <summary>
    /// Record the pose currently on screen WITHOUT telling any director or flagging a cut — the host calls this
    /// just before activating a director over a view something else was producing (the game's first-person
    /// camera), so <see cref="ICameraDirector.Enter"/> receives the real starting point.
    /// </summary>
    public void SeedPose(ViewPose pose)
    {
        _pose = pose;
        _blendDuration = 0f;
    }

    /// <summary>Raise <see cref="Cut"/> for a discontinuity the host caused outside <see cref="Update"/> (e.g. the
    /// view jumping from the game's own camera to a director's). No-op if this frame already cut.</summary>
    public void NotifyExternalCut()
    {
        if (!CutThisFrame)
            RaiseCut();
    }

    /// <summary>
    /// Evaluate the active director for this frame and return the pose to present, or null when idle or when
    /// nothing has ever produced a pose. Advances a blend by <see cref="CameraContext.Dt"/>.
    /// </summary>
    public ViewPose? Update(in CameraContext ctx)
    {
        CutThisFrame = false;
        LastProduced = false;
        if (_active is null)
        {
            _pendingCut = false;
            return null;
        }

        ViewPose? produced = _active.Evaluate(ctx);
        bool cut = _pendingCut || _active.WantsCut;
        _pendingCut = false;

        if (produced is not { } target)
        {
            // No opinion this frame: hold. A blend in flight keeps its clock so it still ends on time.
            if (Blending) _blendElapsed += Math.Max(0f, ctx.Dt);
            if (cut) RaiseCut();
            return _pose;
        }

        LastProduced = true;
        if (cut)
            _blendDuration = 0f;

        ViewPose presented = target;
        if (Blending)
        {
            _blendElapsed += Math.Max(0f, ctx.Dt);
            float u = _blendDuration > 0f ? _blendElapsed / _blendDuration : 1f;
            presented = ViewPose.Blend(_blendFrom, target, ViewPose.SmoothStep(u));
            if (_blendElapsed >= _blendDuration)
                _blendDuration = 0f;
        }

        _pose = presented;
        if (cut) RaiseCut();
        return presented;
    }

    /// <summary>
    /// Fade from the pose on screen into whatever the active director produces over the next
    /// <paramref name="seconds"/> — for a change the HOST initiated without switching director (a new follow target
    /// picked with F glides there instead of jumping). Ignored before the first pose.
    /// </summary>
    public void StartBlend(float seconds) => BeginTransition(CameraTransition.Blend(seconds));

    private void BeginTransition(CameraTransition transition)
    {
        if (transition.IsBlend && _pose is { } from)
        {
            _blendFrom = from;
            _blendElapsed = 0f;
            _blendDuration = transition.Duration;
        }
        else
        {
            // A cut — or a blend with nothing on screen yet to blend from, which can only be a cut.
            _blendDuration = 0f;
            _pendingCut = true;
        }
    }

    private void RaiseCut()
    {
        CutThisFrame = true;
        Cut?.Invoke();
    }

    /// <summary>
    /// The replay spectator's F-key order over the followable ids (QC spectate next): from "no one" to the first
    /// id, then each next id, and past the last back to "no one" (0) — which is how the old SpectatorCamera
    /// returned to free fly. A current id that is no longer listed restarts at the first. <paramref name="ids"/>
    /// must be ascending.
    /// </summary>
    public static int NextFollowId(IReadOnlyList<int> ids, int current)
    {
        if (ids.Count == 0)
            return 0;
        if (current == 0)
            return ids[0];
        for (int i = 0; i < ids.Count; i++)
        {
            if (ids[i] != current)
                continue;
            return i + 1 < ids.Count ? ids[i + 1] : 0;
        }
        return ids[0];
    }

    /// <summary>The next (<paramref name="direction"/> &gt; 0) or previous player, wrapping round and never landing on
    /// "no one" while there is anybody: clicking through the players of a replay. From no one, the first or the last.
    /// <paramref name="ids"/> must be ascending.</summary>
    public static int CycleFollowId(IReadOnlyList<int> ids, int current, int direction)
    {
        if (ids.Count == 0)
            return 0;
        if (direction > 0)
        {
            for (int i = 0; i < ids.Count; i++)
                if (ids[i] > current)
                    return ids[i];
            return ids[0];
        }
        for (int i = ids.Count - 1; i >= 0; i--)
            if (ids[i] < current)
                return ids[i];
        return ids[^1];
    }
}
