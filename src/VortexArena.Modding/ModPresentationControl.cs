// [T75] The policy half of the WASM mod camera and replay-control API (owner approval 2026-12-17, plan doc §0;
// planning/specs/demo-replay-and-spectator.md §8 "WASM mod camera API").
//
// Design note. IModHost is the list of what a stranger's code can reach, so every new member must answer four
// questions before it touches the game: is the capability declared (ModClientSession.GatedHost, before this), is the
// client in a context where the call is allowed (the gate), is the mod inside its rate, and are the values sane. This
// class answers the last three for the camera and the replay timeline, Godot-free so the hostile-module tests run the
// exact code the game does. The game supplies an IModPresentationBackend (game/net/NetGame.ModCamera.cs) that only
// carries out what this class already decided.
//
// Every refusal is a plain 0 to the guest, never a trap: a mod that asks at the wrong moment (a live match, a relay)
// is not misbehaving, it is early. Nothing here throws at the guest for anything it passed.
using System.Numerics;
using System.Runtime.InteropServices;

namespace VortexArena.Modding;

/// <summary>[T75] Where the local viewer is, as far as a mod's camera and time requests are concerned.</summary>
public enum ModViewContext
{
    /// <summary>No session (the menu), or one the backend cannot classify. Everything is refused.</summary>
    None = 0,
    /// <summary>Playing a match: the camera is the player's own eye. Everything is refused.</summary>
    Playing = 1,
    /// <summary>Observing or following someone on a live server. Camera allowed; the timeline is the server's.</summary>
    Spectating = 2,
    /// <summary>Watching through a relay (T80). Camera allowed; the timeline is shared, so time control is refused.</summary>
    RelayViewer = 3,
    /// <summary>A replay this process hosts with nobody else watching. Camera and time control allowed.</summary>
    LocalReplay = 4,
    /// <summary>A replay this process hosts while other viewers are connected: one timeline for all of them. Camera
    /// allowed (it is per viewer); time control refused.</summary>
    SharedReplay = 5,
    /// <summary>A video-capture render, which owns both the camera and the playhead. Everything is refused.</summary>
    CaptureRender = 6,
}

/// <summary>
/// [T75] What the game knows about the viewer, reduced to the facts the mod gate turns on. Filled by NetGame each
/// request (NetGame.ModCamera.cs); classified here so the rule that decides "may a mod move the shared playhead" is
/// the code the hostile-module tests run, not a copy of it.
/// </summary>
public readonly record struct ModViewFacts
{
    /// <summary>A video-capture render owns the camera and playhead.</summary>
    public bool CaptureActive { get; init; }
    /// <summary>The session has a camera host (no host = nothing a mod could drive).</summary>
    public bool HasCameraHost { get; init; }
    /// <summary>This process hosts a replay (has a local timeline).</summary>
    public bool HostsReplay { get; init; }
    /// <summary>ENet peers connected to this process's server, the local client included (a listen server counts
    /// its own client as one peer, so more than one = somebody else is watching the same timeline).</summary>
    public int ConnectedPeers { get; init; }
    /// <summary>The stream comes through a relay (T80), or from a replay another process hosts: the server announced a
    /// replay in its accept (T80 F2, <c>ClientNet.ServerAnnouncedReplay</c>) and this process hosts none itself
    /// (<see cref="ModViewContextRules.IsRelayViewer"/>). Either way the timeline is someone else's and shared.</summary>
    public bool RelayViewer { get; init; }
    /// <summary>A client is connected and its camera is set up.</summary>
    public bool ClientReady { get; init; }
    /// <summary>A tool owns the camera (the --observe camera, the map editor's ortho view).</summary>
    public bool ToolCamera { get; init; }
    /// <summary>Observing, or following another player.</summary>
    public bool Observing { get; init; }
}

/// <summary>[T75] The mod gate's classification of <see cref="ModViewFacts"/>.</summary>
public static class ModViewContextRules
{
    /// <summary>
    /// [T80 F2] The <see cref="ModViewFacts.RelayViewer"/> fact from the handshake: the server's accept announced a
    /// replay (<paramref name="serverAnnouncedReplay"/>: a relay, or a demo replay host) and this process does not host
    /// the replay it watches. The second half matters: a local replay's own client is accepted by its own replay
    /// server, which announces too, and must stay <see cref="ModViewContext.LocalReplay"/> (time control allowed).
    /// <paramref name="observing"/> is required too: the flag comes from the SERVER, so a modified live server could
    /// set it, and Classify ranks RelayViewer above Playing. Everyone on a relay is a spectator; a client that is not
    /// observing stays Playing (everything refused) whatever the server claims.
    /// </summary>
    public static bool IsRelayViewer(bool serverAnnouncedReplay, bool hostsReplay, bool observing)
        => serverAnnouncedReplay && !hostsReplay && observing;

    /// <summary>
    /// Where the viewer is. Order matters: a capture beats everything; a relay viewer never gets
    /// <see cref="ModViewContext.LocalReplay"/> even when it also hosts a replay; a hosted replay is local only while
    /// nobody but the local client is connected; a relay viewer, like a live client, gets nothing before its camera is
    /// ready or while a tool (--observe, the editor) owns the camera.
    /// </summary>
    public static ModViewContext Classify(in ModViewFacts f)
    {
        if (f.CaptureActive)
            return ModViewContext.CaptureRender;
        if (!f.HasCameraHost)
            return ModViewContext.None;
        // [T75 x T80 F2] A relay viewer has no replay SpectatorCamera: its camera is the live client's, so the live rule
        // applies (DesiredCameraDirector: camera ready, never over the --observe pin or the editor's ortho view). Checked
        // here rather than by moving the live check up, so a relay viewer still outranks a hosted replay.
        if (f.RelayViewer)
            return !f.ClientReady || f.ToolCamera ? ModViewContext.None : ModViewContext.RelayViewer;
        if (f.HostsReplay)
            return f.ConnectedPeers > 1 ? ModViewContext.SharedReplay : ModViewContext.LocalReplay;
        if (!f.ClientReady || f.ToolCamera)
            return ModViewContext.None;
        return f.Observing ? ModViewContext.Spectating : ModViewContext.Playing;
    }
}

/// <summary>
/// [T75] What the game provides to carry out mod camera and replay requests that <see cref="ModPresentationControl"/>
/// has already allowed. Implementations must not block and must not call back into the sandbox.
/// </summary>
public interface IModPresentationBackend
{
    /// <summary>The viewer's context, read on every request (it can change between frames).</summary>
    ModViewContext Context { get; }

    /// <summary>True when <paramref name="name"/> (lower case) is a registered camera director.</summary>
    bool HasDirector(string name);

    /// <summary>Run <paramref name="name"/> instead of the user's choice until <see cref="ReleaseCamera"/>.</summary>
    void RequestDirector(string name);

    /// <summary>Present <paramref name="pose"/> through the host's mod director; <paramref name="blendSeconds"/> 0 = cut.
    /// The pose is already finite and clamped.</summary>
    void SetPose(in ModCameraPose pose, float blendSeconds);

    /// <summary>Back to the user's own director (or the game camera). Idempotent.</summary>
    void ReleaseCamera();

    /// <summary>The camera as presented this frame. <see cref="ModCameraFlags.Controllable"/> and
    /// <see cref="ModCameraFlags.ModControlled"/> are filled in by the control, not the backend.</summary>
    bool TryReadCamera(out ModCameraState state);

    /// <summary>The map's bounds (Quake units), or false when unknown.</summary>
    bool TryGetWorldBounds(out Vector3 mins, out Vector3 maxs);

    /// <summary>The local replay timeline; false when there is none. <see cref="ModReplayFlags.Controllable"/> is
    /// filled in by the control.</summary>
    bool TryReadReplay(out ModReplayState state);

    bool Seek(double seconds);
    void SetSpeed(float speed);
    void SetPaused(bool paused);
    bool Step(int ticks);

    /// <summary>Register a playhead trigger owned by the mod (the demo_at semantics: forward play fires it once; a
    /// jump back before it re-arms it).</summary>
    void AddTrigger(double seconds, int tag);
    void ClearTriggers();

    /// <summary>The mod's triggers the backend holds for the CURRENT timeline (fired ones stay until cleared: a jump
    /// back re-arms them). 0 when there is no timeline or it was replaced (the old schedule went with it). The control
    /// reads this rather than keeping its own count, so the cap and <c>mod_status</c> cannot drift from what is held.</summary>
    int TriggerCount { get; }

    /// <summary>Append the mod's triggers the playhead crossed since the last poll, in order.</summary>
    void PollTriggers(List<(int Tag, double Seconds)> fired);
}

/// <summary>
/// [T75] Gate, rate limits and value checks for one running mod's camera and replay requests, and the release when
/// it stops. One instance per mod instance; <see cref="Detach"/> when the mod stops for any reason.
/// </summary>
public sealed class ModPresentationControl
{
    // ---- the limits (ABI.md lists them; change both together) -------------------------------------------------
    public const double DirectorRequestsPerSecond = 2, DirectorRequestBurst = 4;
    /// <summary>Seeks and steps share one bucket: each can rebuild the scene.</summary>
    public const double JumpsPerSecond = 4, JumpBurst = 8;
    /// <summary>Speed and pause changes are cheap but each is a discontinuity for a rewind.</summary>
    public const double RateChangesPerSecond = 10, RateChangeBurst = 10;
    public const double TriggerAddsPerSecond = 16, TriggerAddBurst = 64;
    public const int MaxTriggers = 64;
    public const int MaxStepTicks = 720;
    public const float MaxSpeed = 4f;
    public const int MaxBlendMs = 2000;
    public const float MinFov = 10f, MaxFov = 130f;
    public const int MaxDirectorNameLength = 32;
    /// <summary>Where the backend cannot say how big the map is: the Quake coordinate range.</summary>
    public const float FallbackWorldExtent = 65536f;
    /// <summary>Client events waiting for the mod. Past it new ones are dropped (a mod that never handles them).</summary>
    public const int MaxQueuedEvents = 64;
    public const double MaxTriggerSeconds = 10_000_000;

    private readonly Func<double> _clock;
    private readonly ModRateLimiter _directorRate = new(DirectorRequestsPerSecond, DirectorRequestBurst);
    private readonly ModRateLimiter _jumpRate = new(JumpsPerSecond, JumpBurst);
    private readonly ModRateLimiter _rateChangeRate = new(RateChangesPerSecond, RateChangeBurst);
    private readonly ModRateLimiter _triggerRate = new(TriggerAddsPerSecond, TriggerAddBurst);
    private readonly Queue<(int Id, byte[] Payload)> _events = new();
    private readonly List<(int Tag, double Seconds)> _fired = new();
    private IModPresentationBackend? _backend;
    private bool _cameraHeld;
    private string? _heldDirector;
    private ModCameraPose? _pendingPose;
    private int _pendingBlendMs;

    /// <param name="clock">Real seconds, any origin, for the rate limits (not the game clock, which a replay may pause).</param>
    public ModPresentationControl(Func<double> clock) => _clock = clock ?? throw new ArgumentNullException(nameof(clock));

    /// <summary>
    /// The game's side. Replacing it (a new session, or null when the session ends) first releases the camera and
    /// clears the triggers on the old one: a mod's hold never outlives the session it was granted in.
    /// </summary>
    public IModPresentationBackend? Backend
    {
        get => _backend;
        set
        {
            if (ReferenceEquals(value, _backend))
                return;
            ReleaseAll();
            _backend = value;
        }
    }

    /// <summary>True while the mod has the camera (a requested director or its own pose).</summary>
    public bool CameraHeld => _cameraHeld;

    /// <summary>Triggers the mod has registered and not cleared, as the backend holds them on the current timeline.</summary>
    public int TriggerCount => _backend?.TriggerCount ?? 0;

    /// <summary>Requests refused since the mod started (shown by <c>mod_status</c>).</summary>
    public int Refusals { get; private set; }

    private ModViewContext Context => _backend?.Context ?? ModViewContext.None;

    /// <summary>The camera gate: a replay, a relay, or spectating - never a playing client's own eye, never a capture.</summary>
    public static bool CameraAllowedIn(ModViewContext context) => context is ModViewContext.Spectating
        or ModViewContext.RelayViewer or ModViewContext.LocalReplay or ModViewContext.SharedReplay;

    /// <summary>The time gate: only a replay this process hosts for itself alone.</summary>
    public static bool ReplayAllowedIn(ModViewContext context) => context == ModViewContext.LocalReplay;

    // ---- frame boundaries -------------------------------------------------------------------------------------

    /// <summary>
    /// Before the mod's frame (and its events): close what the gate no longer allows (the player joined the match,
    /// a capture started), and turn the mod's crossed triggers into events.
    /// </summary>
    public void BeginFrame()
    {
        _pendingPose = null;
        ModViewContext context = Context;
        if (_cameraHeld && !CameraAllowedIn(context))
            ReleaseCamera();
        if (_backend is null)
        {
            _events.Clear();
            return;
        }
        if (!ReplayAllowedIn(context))
        {
            if (_backend.TriggerCount > 0)
                _backend.ClearTriggers();
            _events.Clear();
            return;
        }
        if (_backend.TriggerCount == 0)
            return;
        _fired.Clear();
        _backend.PollTriggers(_fired);
        foreach ((int tag, double seconds) in _fired)
        {
            if (_events.Count >= MaxQueuedEvents)
                break;
            var payload = new ModReplayTriggerEvent { Tag = tag, Seconds = seconds };
            _events.Enqueue((ModClientEvent.ReplayTrigger, ToBytes(payload)));
        }
    }

    /// <summary>After the mod's frame: hand the frame's last pose (if any) to the backend.</summary>
    public void EndFrame()
    {
        if (_pendingPose is not { } pose)
            return;
        _pendingPose = null;
        if (_backend is null || !CameraAllowedIn(Context))
            return;
        _backend.SetPose(pose, _pendingBlendMs / 1000f);
        _cameraHeld = true;
        _heldDirector = null;
    }

    /// <summary>The next client event for the mod (<see cref="ModClientEvent"/>), oldest first.</summary>
    public bool TryDequeueEvent(out int id, out byte[] payload)
    {
        if (_events.TryDequeue(out (int Id, byte[] Payload) e))
        {
            id = e.Id;
            payload = e.Payload;
            return true;
        }
        id = 0;
        payload = Array.Empty<byte>();
        return false;
    }

    /// <summary>The mod stopped (unloaded, faulted, replaced, a level change, cl_allow_mods 0): give the camera back,
    /// drop its triggers and anything it had not received yet. Safe to call more than once.</summary>
    public void Detach()
    {
        ReleaseAll();
        _events.Clear();
        Refusals = 0;
    }

    private void ReleaseAll()
    {
        _pendingPose = null;
        _events.Clear();
        ReleaseCamera();
        if (_backend is { TriggerCount: > 0 } backend)
            backend.ClearTriggers();
    }

    private void ReleaseCamera()
    {
        if (_cameraHeld)
            _backend?.ReleaseCamera();
        _cameraHeld = false;
        _heldDirector = null;
    }

    private int Refuse()
    {
        Refusals++;
        return 0;
    }

    // ---- camera -----------------------------------------------------------------------------------------------

    public int RequestDirector(string name)
    {
        if (_backend is not { } backend || !CameraAllowedIn(backend.Context))
            return Refuse();
        // The rate is charged before the name is looked at, so a mod cannot probe names (or spin the host's lookup)
        // faster than it could switch directors.
        if (!_directorRate.TryConsume(0, _clock()))
            return Refuse();
        string key = (name ?? "").Trim().ToLowerInvariant();
        if (!IsDirectorName(key) || key == "mod" || !backend.HasDirector(key))
            return Refuse();
        _pendingPose = null;
        if (_heldDirector != key)
            backend.RequestDirector(key);
        _cameraHeld = true;
        _heldDirector = key;
        return 1;
    }

    /// <summary>Lower-case letters, digits, '_' and '-'; 1 to <see cref="MaxDirectorNameLength"/> characters.</summary>
    public static bool IsDirectorName(string name)
    {
        if (name.Length is 0 or > MaxDirectorNameLength)
            return false;
        foreach (char c in name)
            if (!(c is >= 'a' and <= 'z' || char.IsAsciiDigit(c) || c is '_' or '-'))
                return false;
        return true;
    }

    public int SetPose(in ModCameraPose pose, int blendMs)
    {
        if (_backend is not { } backend || !CameraAllowedIn(backend.Context))
            return Refuse();
        if (!TrySanitize(pose, backend, out ModCameraPose clean))
            return Refuse();
        // One pose per rendered frame: a second call before EndFrame replaces the first, so a mod that calls this a
        // thousand times a frame costs the host one pose.
        _pendingPose = clean;
        _pendingBlendMs = Math.Clamp(blendMs, 0, MaxBlendMs);
        return 1;
    }

    /// <summary>
    /// A pose the host can present: every field finite (else refused), the origin inside the map, the angles wrapped
    /// (pitch clamped to ±90), the fov 0 or 10..130.
    /// </summary>
    public static bool TrySanitize(in ModCameraPose pose, IModPresentationBackend? backend, out ModCameraPose clean)
    {
        clean = default;
        if (!float.IsFinite(pose.OriginX) || !float.IsFinite(pose.OriginY) || !float.IsFinite(pose.OriginZ)
            || !float.IsFinite(pose.Pitch) || !float.IsFinite(pose.Yaw) || !float.IsFinite(pose.Roll)
            || !float.IsFinite(pose.Fov))
            return false;
        Vector3 mins = new(-FallbackWorldExtent), maxs = new(FallbackWorldExtent);
        if (backend is not null && backend.TryGetWorldBounds(out Vector3 bmin, out Vector3 bmax)
            && IsFinite(bmin) && IsFinite(bmax) && bmin.X <= bmax.X && bmin.Y <= bmax.Y && bmin.Z <= bmax.Z)
        {
            mins = bmin;
            maxs = bmax;
        }
        clean = new ModCameraPose
        {
            OriginX = Math.Clamp(pose.OriginX, mins.X, maxs.X),
            OriginY = Math.Clamp(pose.OriginY, mins.Y, maxs.Y),
            OriginZ = Math.Clamp(pose.OriginZ, mins.Z, maxs.Z),
            Pitch = Math.Clamp(Wrap180(pose.Pitch), -90f, 90f),
            Yaw = Wrap180(pose.Yaw),
            Roll = Wrap180(pose.Roll),
            Fov = pose.Fov == 0f ? 0f : Math.Clamp(pose.Fov, MinFov, MaxFov),
        };
        return true;
    }

    private static float Wrap180(float degrees)
    {
        float d = MathF.IEEERemainder(degrees, 360f); // exact for any finite input, unlike repeated subtraction
        return d <= -180f ? d + 360f : d > 180f ? d - 360f : d;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public int Release()
    {
        _pendingPose = null;
        if (!_cameraHeld)
            return 0;
        ReleaseCamera();
        return 1;
    }

    public int ReadCamera(Span<byte> destination)
    {
        if (_backend is not { } backend || !backend.TryReadCamera(out ModCameraState state))
            return -1;
        var flags = (ModCameraFlags)state.Flags & ~(ModCameraFlags.Controllable | ModCameraFlags.ModControlled);
        if (CameraAllowedIn(backend.Context)) flags |= ModCameraFlags.Controllable;
        if (_cameraHeld) flags |= ModCameraFlags.ModControlled;
        state.Flags = (int)flags;
        return Copy(state, destination);
    }

    // ---- replay -----------------------------------------------------------------------------------------------

    private IModPresentationBackend? ReplayBackend()
        => _backend is { } backend && ReplayAllowedIn(backend.Context) ? backend : null;

    public int ReadReplay(Span<byte> destination)
    {
        if (ReplayBackend() is not { } backend || !backend.TryReadReplay(out ModReplayState state))
            return -1;
        state.Flags = (int)(((ModReplayFlags)state.Flags & ~ModReplayFlags.Controllable) | ModReplayFlags.Controllable);
        return Copy(state, destination);
    }

    public int Seek(double seconds)
    {
        if (ReplayBackend() is not { } backend || !double.IsFinite(seconds) || !_jumpRate.TryConsume(0, _clock()))
            return Refuse();
        if (!backend.TryReadReplay(out ModReplayState state))
            return Refuse();
        double target = Math.Clamp(seconds, 0, Math.Max(0, state.Duration));
        return backend.Seek(target) ? 1 : Refuse();
    }

    public int SetSpeed(float speed)
    {
        if (ReplayBackend() is not { } backend || !float.IsFinite(speed) || !_rateChangeRate.TryConsume(0, _clock()))
            return Refuse();
        backend.SetSpeed(Math.Clamp(speed, -MaxSpeed, MaxSpeed));
        return 1;
    }

    public int SetPaused(bool paused)
    {
        if (ReplayBackend() is not { } backend || !_rateChangeRate.TryConsume(0, _clock()))
            return Refuse();
        backend.SetPaused(paused);
        return 1;
    }

    public int Step(int ticks)
    {
        if (ReplayBackend() is not { } backend || !_jumpRate.TryConsume(0, _clock()))
            return Refuse();
        return backend.Step(Math.Clamp(ticks, -MaxStepTicks, MaxStepTicks)) ? 1 : 0;
    }

    public int At(double seconds, int tag)
    {
        if (ReplayBackend() is not { } backend || !double.IsFinite(seconds) || seconds < 0 || seconds > MaxTriggerSeconds
            || tag < 0 || backend.TriggerCount >= MaxTriggers || !_triggerRate.TryConsume(0, _clock()))
            return Refuse();
        int before = backend.TriggerCount;
        backend.AddTrigger(seconds, tag);
        return backend.TriggerCount > before ? 1 : 0;
    }

    public int AtClear()
    {
        int n = TriggerCount;
        if (n > 0)
            _backend!.ClearTriggers();
        return n;
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static int Copy<T>(T record, Span<byte> destination) where T : unmanaged
    {
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref record, 1));
        int count = Math.Min(bytes.Length, destination.Length);
        bytes[..count].CopyTo(destination);
        return count;
    }

    private static byte[] ToBytes<T>(T record) where T : unmanaged
        => MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref record, 1)).ToArray();
}
