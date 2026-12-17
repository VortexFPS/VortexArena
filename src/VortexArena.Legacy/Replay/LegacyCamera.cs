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
/// Registered: free fly and follow (T77). The action camera (T79) and camera paths (T75) register through
/// <see cref="Core"/> when they land; nothing here assumes which directors exist. The follow target starts on the
/// recorded player and can be cycled (<see cref="CycleFollow"/>). A timeline discontinuity (a seek) is passed on
/// one way (<see cref="TimelineDiscontinuity"/>), as on the native replay.
/// </summary>
public sealed class LegacyCameraOverride
{
    /// <summary>Seconds a director switch glides over (CameraDirectorHost.SwitchBlendSeconds).</summary>
    public const float SwitchBlendSeconds = 0.3f;

    private readonly List<CameraEntity> _entities = new();
    private bool _driving;

    public LegacyCameraOverride(Func<LegacyClientSession?> session, IWorldQuery world)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Sampler = new LegacyEntitySampler(session);
        World = world ?? throw new ArgumentNullException(nameof(world));
        Core.Register(new FreeFlyDirector());
        Core.Register(new FollowDirector());
    }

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
        CameraContext ctx = new(time, dt, Sampler, World, Core.FollowedId, input);
        ViewPose? pose = Core.HostFrame(director, ctx, _driving, () => programView, releaseWhenIdle: true, SwitchBlendSeconds);
        _driving = pose is not null;
        return pose;
    }

    /// <summary>The replay timeline jumped: tell the active director (it must not glide across the jump).</summary>
    public void TimelineDiscontinuity() => Core.NotifyTimelineDiscontinuity();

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
