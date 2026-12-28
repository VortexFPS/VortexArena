// [T81] Legacy .dem camera override: the camera-core seams (T77) over a DarkPlaces playback, and the director host
// the legacy renderer asks for a pose at its one camera choke point.
//
// Design note (owner decision 2026-12-16): camera paths and the action camera OVERRIDE the client program's view at
// the renderer rather than drive Xonotic's own CSQC demo camera (camera_enable): the program keeps computing its
// view (it culls and predicts from it), the renderer draws from the director's pose instead, and the HUD and the
// viewmodel - which belong to the recorded player's eye - are hidden while a director drives. The audio listener
// moves with the drawn camera. Everything with a decision in it is here, Godot-free; GodotLegacyPresentation only
// applies the pose.
using System.Numerics;
using VortexArena.Common.Gameplay;
using VortexArena.Formats.Bsp;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Protocol;
using VortexArena.Net.Camera;
using VortexArena.QuakeC;

namespace VortexArena.Legacy.Replay;

/// <summary>
/// [T81] <see cref="IEntitySampler"/> over a legacy session: the players of the recording (server entities
/// 1..maxclients with a scoreboard name). A player's pose is the client program's own entity for it when the
/// program has one (Xonotic networks players as CSQC entities, and its entity holds the interpolated origin the
/// renderer draws), else the engine's entity frames, interpolated between their last two states as
/// CL_LerpPoint does. The recorded player's <see cref="EntityPose.ViewAngles"/> are the recording's view angles.
/// Only "now" is answered (<see cref="IsTimeAddressable"/> false): a legacy playback holds one instant.
/// </summary>
public sealed class LegacyEntitySampler : IEntitySampler
{
    private readonly Func<LegacyClientSession?> _session;

    public LegacyEntitySampler(Func<LegacyClientSession?> session) =>
        _session = session ?? throw new ArgumentNullException(nameof(session));

    public bool IsTimeAddressable => false;

    public void GetEntities(List<CameraEntity> into)
    {
        into.Clear();
        if (_session() is not { } s) return;
        CsqcClientState st = s.State;
        int max = Math.Min(st.MaxClients, st.Scores.Length);
        for (int i = 0; i < max; i++)
        {
            CsqcPlayerInfo info = st.Scores[i];
            if (string.IsNullOrEmpty(info.Name)) continue;
            int id = i + 1;
            if (!HasPose(s, id)) continue;
            // DarkPlaces colours: top << 4 | bottom; a team game paints a team's players one bottom colour.
            into.Add(new CameraEntity(id, CameraEntityKind.Player, info.Colors & 15, IsDead: false));
        }
    }

    public bool TrySample(int id, double time, out EntityPose pose)
    {
        pose = default;
        if (_session() is not { } s || id <= 0 || id >= DpProtocol.MaxEdicts) return false;
        Vector3? view = id == s.State.PlayerEntity ? ToVector(s.State.ViewAngles) : null;
        if (s.Host is { } host && host.EdictForServerEntity(id) is int edict and > 0 && !host.Vm.IsFree(edict))
        {
            QcVector origin = host.Vm.FieldVector(edict, host.Fields.Origin);
            QcVector angles = host.Vm.FieldVector(edict, host.Fields.Angles);
            if (!Finite(origin)) return false;
            pose = new EntityPose(ToVector(origin), ToVector(angles), view);
            return true;
        }
        DpEntityTable table = s.Client.Parser.Entities;
        if (id >= table.Count) return false;
        ref readonly EntityState current = ref table.Current(id);
        if (!current.IsActive) return false;
        ref readonly EntityState previous = ref table.Previous(id);
        float frac = LerpFraction(s);
        Vector3 o = previous.IsActive && Vector3.DistanceSquared(previous.Origin, current.Origin) < 1000f * 1000f
            ? Vector3.Lerp(previous.Origin, current.Origin, frac)
            : current.Origin;
        pose = new EntityPose(o, current.Angles, view);
        return true;
    }

    private static bool HasPose(LegacyClientSession s, int id)
    {
        if (s.Host is { } host && host.EdictForServerEntity(id) is int edict and > 0 && !host.Vm.IsFree(edict)) return true;
        DpEntityTable table = s.Client.Parser.Entities;
        return id < table.Count && table.Current(id).IsActive;
    }

    // CL_LerpPoint: where the clock sits between the last two stamps.
    private static float LerpFraction(LegacyClientSession s)
    {
        double span = Math.Min(s.Clock.ServerTime - s.Clock.ServerPrevTime, 0.1);
        if (!(span > 0)) return 1f;
        return (float)Math.Clamp((s.Clock.Time - (s.Clock.ServerTime - span)) / span, 0, 1);
    }

    private static bool Finite(QcVector v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    internal static Vector3 ToVector(QcVector v) => new(v.X, v.Y, v.Z);
}

/// <summary>
/// [T81] <see cref="IWorldQuery"/> over the legacy client's collision world (<see cref="ILegacyWorld"/>: the
/// DarkPlaces-exact BSP collision the client program's own traces use) and the map's PVS. Traces are world-only
/// (MOVE_WORLDONLY: a camera is not stopped by players) against solid and player clip. A legacy map has no
/// Vortex warpzones, so a trace never crosses one. Every provider is read per call: a level change swaps both.
/// </summary>
public sealed class LegacyWorldQuery : IWorldQuery
{
    private const int MoveWorldOnly = 3;
    private const int HitMask = BspLegacyWorld.ContentsSolid | BspLegacyWorld.ContentsPlayerClip;

    private readonly Func<ILegacyWorld?> _world;
    private readonly Func<BspPvs?> _pvs;

    public LegacyWorldQuery(Func<ILegacyWorld?> world, Func<BspPvs?>? pvs = null)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _pvs = pvs ?? (static () => null);
    }

    public CameraTraceResult TraceLine(Vector3 start, Vector3 end) => Trace(start, Vector3.Zero, Vector3.Zero, end, isLine: true);

    public CameraTraceResult TraceBox(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end) => Trace(start, mins, maxs, end, isLine: false);

    private CameraTraceResult Trace(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end, bool isLine)
    {
        if (_world() is not { } world) return CameraTraceResult.Miss(end);
        LegacyTrace t = world.Trace(Q(start), Q(mins), Q(maxs), Q(end), MoveWorldOnly, 0, HitMask, isLine);
        if (!float.IsFinite(t.Fraction)) return CameraTraceResult.Miss(end);
        Vector3 normal = t.Fraction < 1f ? LegacyEntitySampler.ToVector(t.PlaneNormal) : Vector3.Zero;
        return new CameraTraceResult(t.Fraction, LegacyEntitySampler.ToVector(t.EndPos), normal, t.StartSolid, t.AllSolid,
            0, WarpzoneTransformChain.Identity);
    }

    public int PointContents(Vector3 point) => _world()?.PointSuperContents(Q(point)) ?? 0;

    public bool HasPvs => _pvs() is { HasVis: true };

    public int LeafAt(Vector3 point) => _pvs()?.FindLeaf(point) ?? -1;

    public int ClusterAt(Vector3 point)
    {
        if (_pvs() is not { HasVis: true } pvs) return -1;
        return pvs.LeafCluster(pvs.FindLeaf(point));
    }

    public bool ClustersVisible(int from, int to)
    {
        if (from < 0 || to < 0 || _pvs() is not { HasVis: true } pvs) return true;
        return pvs.ClustersVisible(from, to);
    }

    public bool PointsPotentiallyVisible(Vector3 a, Vector3 b)
    {
        if (_pvs() is not { HasVis: true } pvs) return true;
        int ca = pvs.LeafCluster(pvs.FindLeaf(a)), cb = pvs.LeafCluster(pvs.FindLeaf(b));
        return ca < 0 || cb < 0 || pvs.ClustersVisible(ca, cb);
    }

    private static QcVector Q(Vector3 v) => new(v.X, v.Y, v.Z);
}

/// <summary>
/// [T81] The camera-director host of a legacy playback: <c>cl_camera_director</c> names a director, and while one
/// is named and has an opinion its pose REPLACES the client program's view at the renderer. Godot-free; the game
/// calls <see cref="Frame"/> from the renderer's choke point (GodotLegacyPresentation's RenderScene) with the view
/// the program set, and draws whatever comes back.
///
/// Registered: free fly and follow (T77) and the action camera (T79, <see cref="ActionCam"/>); camera paths (T75, the
/// "campath" ScriptedDirector) are registered by the game through <see cref="Core"/>; nothing here assumes which directors exist. The follow target starts on the
/// recorded player and can be cycled (<see cref="CycleFollow"/>). A timeline discontinuity (a seek) is passed on
/// one way (<see cref="TimelineDiscontinuity"/>), as on the native replay.
/// </summary>
public sealed class LegacyCameraOverride
{
    /// <summary>Seconds a director switch glides over (CameraDirectorHost.SwitchBlendSeconds).</summary>
    public const float SwitchBlendSeconds = 0.3f;

    private readonly List<CameraEntity> _entities = new();
    private bool _driving;
    // The director the last Frame resolved and that returned no pose (null when it drove, or none resolved): the
    // next frame is not expected to be driven by it, so the renderer keeps the program's own view settings.
    private string? _declined;

    public LegacyCameraOverride(Func<LegacyClientSession?> session, IWorldQuery world)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Sampler = new LegacyEntitySampler(session);
        World = world ?? throw new ArgumentNullException(nameof(world));
        Core.Register(new FreeFlyDirector());
        Core.Register(new FollowDirector());
        // [T79] The recorded player is followed from the start (Frame), so AutoSubject only matters for a recording
        // whose player entity is not known yet; the legacy view angles reach it through LegacyEntitySampler.
        ActionCam = new ActionCamDirector { AutoSubject = true };
        Core.Register(ActionCam);
    }

    /// <summary>[T79] The action camera; the game sets its <see cref="ActionCamDirector.Settings"/> from the
    /// <c>cl_actioncam_*</c> cvars.</summary>
    public ActionCamDirector ActionCam { get; }

    /// <summary>[T75] The interactive action cameras a camera-path script's "action" shots use over this playback
    /// (the sampler holds one instant, so the time-pure variant cannot answer; see ActionShotSource.cs). Reset with
    /// the world, like <see cref="ActionCam"/>.</summary>
    public VortexArena.Net.Cinematic.LiveActionShots ScriptActions { get; } = new();

    // The collision world the action camera's memo (flooded rooms) was built against.
    private object? _actionCamWorld;

    public CameraDirectorCore Core { get; } = new();
    public LegacyEntitySampler Sampler { get; }
    public IWorldQuery World { get; }
    public Func<LegacyClientSession?> Session { get; }

    /// <summary>True when the last <see cref="Frame"/> replaced the program's view: the renderer hides the HUD and
    /// the viewmodel, shows the recorded player's own body, and puts the listener at the camera.</summary>
    public bool Driving => _driving;

    /// <summary>True when the drawn pose sits at the followed player's eye (a first-person director): the eye's
    /// attachments then stay (CameraDirectorCore.PresentingFirstPerson).</summary>
    public bool PresentingFirstPerson => _driving && Core.PresentingFirstPerson;

    /// <summary>
    /// One rendered frame. <paramref name="desired"/> is <c>cl_camera_director</c> (empty: the program's own view,
    /// null returned). <paramref name="programView"/> is the view the client program set for this frame: a director
    /// that takes over starts from it (free fly continues from the recorded player's eye). Returns the pose to draw,
    /// or null to draw the program's view.
    /// </summary>
    public ViewPose? Frame(string? desired, ViewPose programView, double time, float dt, CameraInput input)
    {
        string? director = Core.ResolveDirector(desired, null, out _);
        if (Core.FollowedId == 0 && Session() is { } s && s.State.PlayerEntity > 0)
            Core.FollowedId = s.State.PlayerEntity;
        // A level change (or a restarted playback that rebuilt the world) makes the action camera's rooms stale.
        object? world = Session()?.Presentation.World;
        if (!ReferenceEquals(world, _actionCamWorld))
        {
            _actionCamWorld = world;
            ActionCam.InvalidateWorld();
            ScriptActions.Reset();
        }
        CameraContext ctx = new(time, dt, Sampler, World, Core.FollowedId, input);
        ViewPose? pose = Core.HostFrame(director, ctx, _driving, () => programView, releaseWhenIdle: true, SwitchBlendSeconds);
        if (_pendingPlace is { } place && Core.Active is FreeFlyDirector)
        {
            // [T75] campath_goto: free fly continues from the key (set once free fly is the one driving, or the
            // take-over seed from the program's view would replace it).
            Core.SetPose(place, ctx);
            pose = place;
            _pendingPlace = null;
        }
        _driving = pose is not null;
        _declined = pose is null ? director : null;
        return pose;
    }

    /// <summary>
    /// Asked BEFORE the program draws (its entities are added before <see cref="Frame"/> runs, and whether the
    /// viewmodel or the recorded player's body is hidden, and whether to cull from the program's view, has to be
    /// decided for them): will a director drive this frame? True while one drives; true when
    /// <paramref name="desired"/> names a REGISTERED director that has not just declined (it is about to take
    /// over); false for an unknown name (a director only the native client has, a typo) and for a director that
    /// returned no pose last frame (follow with nobody to follow) - the program's own first-person view is drawn
    /// then, and it must keep its own settings. A director that declined is asked again every frame and takes
    /// over one frame late when it has a pose.
    /// </summary>
    public bool ExpectsToDrive(string? desired)
    {
        if (_driving) return true;
        string? director = Core.ResolveDirector(desired, null, out _);
        return director is not null && !string.Equals(director, _declined, StringComparison.OrdinalIgnoreCase);
    }

    private ViewPose? _pendingPlace;

    /// <summary>[T75] Put the free-fly camera at <paramref name="pose"/> (a camera-path key): applied on the first
    /// frame free fly drives. The caller selects free fly (<c>cl_camera_director freefly</c>).</summary>
    public void PlaceFreeFly(ViewPose pose) => _pendingPlace = pose;

    /// <summary>The replay timeline jumped: tell the active director (it must not glide across the jump).</summary>
    public void TimelineDiscontinuity() => Core.NotifyTimelineDiscontinuity();

    /// <summary>
    /// [T65 x T75] A video capture pins its camera from here on (called on the seek's step, before the first frame
    /// after it draws). Whatever ran before the seek leaves nothing behind that the clip could depend on:
    /// <list type="bullet">
    ///   <item>no director is active, and none counts as driving: the pinned one takes over with a CUT on the next
    ///   frame, not the 0.3 s switch blend from whatever the viewer's <c>cl_camera_director</c> showed — with a short
    ///   pre-roll that blend would reach the clip's first frames;</item>
    ///   <item>the interactive action cameras (the director and a script's action shots) forget their rooms and
    ///   trajectories: a flood is budgeted per evaluation (ActionCamDirector.InteractiveFloodBudget), so rooms flooded
    ///   on the machine-dependent number of frames before the seek would change the picks in the clip. From a cold
    ///   start, one evaluation per fixed-step frame floods the same rooms in every render.</item>
    /// </list>
    /// A free-fly start pose (<see cref="PlaceFreeFly"/>) is kept.
    /// </summary>
    public void BeginCapture()
    {
        Core.Deactivate();
        _driving = false;
        _declined = null;
        ActionCam.InvalidateWorld();
        ScriptActions.Reset();
    }

    /// <summary>Follow the next (<paramref name="direction"/> &gt; 0) or previous player of the recording, in
    /// entity order, wrapping. Returns the new target, or 0 when nobody is there.</summary>
    public int CycleFollow(int direction)
    {
        Sampler.GetEntities(_entities);
        if (_entities.Count == 0) return 0;
        int current = Core.FollowedId, index = -1;
        for (int i = 0; i < _entities.Count; i++)
            if (_entities[i].Id == current) index = i;
        int next = index < 0 ? (direction >= 0 ? 0 : _entities.Count - 1)
            : ((index + Math.Sign(direction == 0 ? 1 : direction)) % _entities.Count + _entities.Count) % _entities.Count;
        Core.FollowedId = _entities[next].Id;
        Core.StartBlend(SwitchBlendSeconds);
        return Core.FollowedId;
    }
}

/// <summary>
/// [T81] What the legacy renderer does differently while a camera director drives (owner decision 2026-12-16): the
/// decisions GodotLegacyPresentation applies, Godot-free so they can be tested. A director's camera is not the
/// recorded player's eye, so the HUD (drawn for that eye) is cleared, the viewmodel (RF_VIEWMODEL) is hidden and the
/// recorded player's own body (RF_EXTERNALMODEL, hidden in first person) is shown; the program's PVS is not used to
/// cull, since it was computed for the wrong place; and the listener is at the drawn camera.
/// </summary>
public static class LegacyCameraView
{
    /// <summary>DarkPlaces RF_VIEWMODEL and RF_EXTERNALMODEL (csprogs renderflags).</summary>
    public const int RfViewModel = 1, RfExternalModel = 2;

    /// <summary>The render flag that hides an entity from the drawn view.</summary>
    public static int HiddenInViewFlag(bool cameraDriven) => cameraDriven ? RfViewModel : RfExternalModel;

    /// <summary>Whether an entity with <paramref name="renderFlags"/> is hidden from the drawn view.</summary>
    public static bool HiddenInView(int renderFlags, bool cameraDriven) => (renderFlags & HiddenInViewFlag(cameraDriven)) != 0;

    /// <summary>Whether entities may be culled by the program's PVS this frame.</summary>
    public static bool CullsFromProgramView(bool cameraDriven) => !cameraDriven;

    /// <summary>Whether the program's 2D drawing (the HUD) is shown over this frame.</summary>
    public static bool ShowsHud(bool cameraOverridden) => !cameraOverridden;

    /// <summary>Whether the listener follows the drawn camera even where the program put it elsewhere.</summary>
    public static bool ListenerAtCamera(bool listenerOverriddenByProgram, bool cameraOverridden) => !listenerOverriddenByProgram || cameraOverridden;

    /// <summary>Free fly's movement from DarkPlaces' held buttons (Xonotic's own bindings, as the legacy menu's
    /// console runs them): forward, side and up axes in [-1, 1]; opposite keys cancel.</summary>
    public static (float Forward, float Side, float Up) MoveAxes(in VortexArena.Legacy.Presentation.LegacyHeldButtons held)
    {
        static float Axis(bool plus, bool minus) => (plus ? 1f : 0f) - (minus ? 1f : 0f);
        return (Axis(held.Forward, held.Back), Axis(held.MoveRight, held.MoveLeft), Axis(held.MoveUp || held.Jump, held.MoveDown || held.Button5));
    }
}
