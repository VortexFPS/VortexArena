// Camera paths (T75) — shot sources: what turns a shot and a demo time into a camera pose.
//
// Design note. The spec's four sources (Cinematic, Follow, FreeStatic, Director) are four IShotSource
// implementations registered by name in a ShotSourceRegistry, not cases of an enum. A script names its source as a
// string, the evaluator looks it up, and a source the build does not know is reported on load and skipped at
// playback (the nearest shot that can be shown stands in). That is the seam the action camera (T79) plugs into:
// it is a built-in source of its own (ActionShotSource, "action", over T79's time-pure variant), and a Director
// shot naming "action" (the default) reaches the same source when the host's registered "action" director is the
// interactive one (ActionShotSource.cs).
//
// Every source must be PURE in (shot, t, sampler, environment): the script's EvaluateAt promises that, and a video
// capture relies on it. A source may sample the entity sampler at other times than t (the chase smoothing does,
// on the recorded tick grid), but never keep anything from one call to the next.
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.RegularExpressions;
using VortexArena.Net.Camera;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] The built-in source names (the <c>"source"</c> values of a <c>.xgcs</c> shot).</summary>
public static class ShotSourceNames
{
    public const string Cinematic = "cinematic";
    public const string Follow = "follow";
    public const string Static = "static";
    public const string Director = "director";

    /// <summary>[T79] The action camera, time-pure (<see cref="ActionShotSource"/>).</summary>
    public const string Action = "action";

    /// <summary>The director a Director shot with no <c>"director"</c> name hands its time to: the action camera (T79).</summary>
    public const string DefaultDirector = "action";
}

/// <summary>[T75] A source's answer: the pose, and the subject whose eye it sits at (0 = not first person).</summary>
public readonly record struct ShotPose(ViewPose Pose, int FirstPersonId = 0);

/// <summary>[T75] What a source may read for one evaluation.</summary>
public readonly struct ShotContext
{
    public readonly double Time;
    public readonly IEntitySampler Sampler;
    public readonly CinematicEnvironment Environment;
    public readonly CinematicScript Script;
    public readonly int ShotIndex;

    public ShotContext(double time, IEntitySampler sampler, CinematicEnvironment environment, CinematicScript script,
        int shotIndex)
    {
        Time = time;
        Sampler = sampler;
        Environment = environment;
        Script = script;
        ShotIndex = shotIndex;
    }

    /// <summary>The subject's eye (origin + eye height) and pose at <paramref name="time"/>, by RECORDED id.</summary>
    public bool TryEye(int recordedId, double time, out Vector3 eye, out EntityPose pose)
    {
        eye = default;
        pose = default;
        if (recordedId <= 0 || !Sampler.TrySample(Environment.MapId(recordedId), time, out pose))
            return false;
        if (!IsFinite(pose.Origin))
            return false;
        eye = pose.Origin + new Vector3(0f, 0f, Environment.EyeHeight);
        return true;
    }

    internal static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>[T75] One kind of shot. Implementations must be pure (see the file note) and must not throw on a
/// hostile shot that passed validation; a pose they cannot produce is null.</summary>
public interface IShotSource
{
    /// <summary>The registered name, lower case (what <see cref="CinematicShot.Source"/> holds).</summary>
    string Name { get; }

    /// <summary>The pose of <paramref name="shot"/> at <paramref name="ctx"/>.Time, or null ("no opinion").</summary>
    ShotPose? Evaluate(CinematicShot shot, in ShotContext ctx);

    /// <summary>Structural problems with a shot of this kind (a path with no keys), or null when it is usable.</summary>
    string? Validate(CinematicShot shot);

    /// <summary>[T75] A shot that loads but will show nothing (a director shot on the action camera with nobody to
    /// watch): a WARNING on load and save, so an existing file still opens, but the author is told why the camera
    /// holds the previous shot there. Null = nothing to say.</summary>
    string? Advise(CinematicShot shot, ShotSourceRegistry sources) => null;
}

/// <summary>[T75] Shot sources by name. <see cref="Default"/> holds the four built-ins; hosts and features add more.</summary>
public sealed class ShotSourceRegistry
{
    private static readonly Regex NamePattern = new("^[a-z0-9][a-z0-9_.-]{0,31}$", RegexOptions.CultureInvariant);
    private readonly Dictionary<string, IShotSource> _sources = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    /// <summary>The process-wide registry every script uses unless a host passes its own.</summary>
    public static ShotSourceRegistry Default { get; } = CreateBuiltIn();

    /// <summary>A registry holding only the built-in sources.</summary>
    public static ShotSourceRegistry CreateBuiltIn()
    {
        var r = new ShotSourceRegistry();
        r.Register(new CinematicPathSource());
        r.Register(new FollowShotSource());
        r.Register(new StaticShotSource());
        r.Register(new DirectorShotSource());
        r.Register(new ActionShotSource()); // [T79] the action camera (ActionShotSource.cs)
        return r;
    }

    /// <summary>Whether <paramref name="name"/> is a legal source name (also what the file validator accepts).</summary>
    public static bool IsValidName(string? name) => name is not null && NamePattern.IsMatch(name);

    /// <summary>Add or replace a source.</summary>
    public void Register(IShotSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!IsValidName(source.Name))
            throw new ArgumentException($"invalid shot source name '{source.Name}'", nameof(source));
        lock (_sync)
            _sources[source.Name] = source;
    }

    public bool TryGet(string name, out IShotSource source)
    {
        lock (_sync)
            return _sources.TryGetValue(name, out source!);
    }

    /// <summary>The registered names, sorted.</summary>
    public IReadOnlyList<string> Names
    {
        get
        {
            lock (_sync)
            {
                var names = new List<string>(_sources.Keys);
                names.Sort(StringComparer.Ordinal);
                return names;
            }
        }
    }
}

/// <summary>
/// [T75] A keyframed path (spec §4.2 "Cinematic"): time-aware Catmull-Rom position, slerped orientation, eased
/// segments, lerped fov, and per-key look-at. Keys outside the shot's span still shape the curve (a shot carved out
/// of a longer path keeps its tangents).
/// </summary>
public sealed class CinematicPathSource : IShotSource
{
    public string Name => ShotSourceNames.Cinematic;

    public string? Validate(CinematicShot shot) => shot.Keys.Count == 0 ? "a cinematic shot needs at least one keyframe" : null;

    public ShotPose? Evaluate(CinematicShot shot, in ShotContext ctx) => EvaluatePath(shot.Keys, ctx.Time, ctx) is { } p ? new ShotPose(p) : null;

    /// <summary>The path through <paramref name="keys"/> (ascending time) at <paramref name="t"/>.</summary>
    public static ViewPose? EvaluatePath(IReadOnlyList<PoseKey> keys, double t, in ShotContext ctx)
    {
        int n = keys.Count;
        if (n == 0)
            return null;
        if (n == 1 || t <= keys[0].Time)
            return new ViewPose(keys[0].Position, AimAngles(keys[0], keys[0].Position, t, ctx), EffectiveFov(keys, 0));
        if (t >= keys[n - 1].Time)
            return new ViewPose(keys[n - 1].Position, AimAngles(keys[n - 1], keys[n - 1].Position, t, ctx), EffectiveFov(keys, n - 1));

        int i = Bracket(keys, t);
        PoseKey a = keys[i], b = keys[i + 1];
        double span = b.Time - a.Time;
        float u = span > 0 ? (float)((t - a.Time) / span) : 1f;
        float e = CinematicMath.Ease(a.Ease, u);

        (Vector3 p0, double t0) = i > 0 ? (keys[i - 1].Position, keys[i - 1].Time) : CinematicMath.PhantomBefore(a.Position, a.Time, b.Position, b.Time);
        (Vector3 p3, double t3) = i + 2 < n ? (keys[i + 2].Position, keys[i + 2].Time) : CinematicMath.PhantomAfter(b.Position, b.Time, a.Position, a.Time);
        Vector3 pos = CinematicMath.CatmullRom(p0, a.Position, b.Position, p3, t0, a.Time, b.Time, t3, e);

        Vector3 angA = AimAngles(a, pos, t, ctx);
        Vector3 angB = AimAngles(b, pos, t, ctx);
        Vector3 ang = CinematicMath.SlerpAngles(angA, angB, e);
        float fov = CinematicMath.LerpFov(EffectiveFov(keys, i), EffectiveFov(keys, i + 1), e);
        return new ViewPose(pos, ang, fov);
    }

    /// <summary>
    /// Key <paramref name="i"/>'s fov with 0 read as "unchanged": the nearest earlier key that sets one, else the
    /// first later key that does, else 0 (the viewer's own, for the whole path). Resolving per key rather than per
    /// segment keeps the fov continuous across a key without one: 90 → (unset) → (unset) holds 90 throughout,
    /// where a per-segment borrow would ease to 90 and then drop to the viewer's own at the second key.
    /// A linear scan; paths are short and an all-unset path (the usual recorded fly-through) ends at the first key.
    /// </summary>
    internal static float EffectiveFov(IReadOnlyList<PoseKey> keys, int i)
    {
        for (int j = i; j >= 0; j--)
            if (keys[j].Fov > 0f)
                return keys[j].Fov;
        for (int j = i + 1; j < keys.Count; j++)
            if (keys[j].Fov > 0f)
                return keys[j].Fov;
        return 0f;
    }

    /// <summary>The last key index whose time is ≤ <paramref name="t"/> (keys[0].Time &lt; t &lt; keys[^1].Time).</summary>
    private static int Bracket(IReadOnlyList<PoseKey> keys, double t)
    {
        int lo = 0, hi = keys.Count - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (keys[mid].Time <= t)
                lo = mid;
            else
                hi = mid - 1;
        }
        return lo;
    }

    internal static ViewPose KeyPose(PoseKey k, Vector3 pos, double t, in ShotContext ctx)
        => new(pos, AimAngles(k, pos, t, ctx), k.Fov);

    /// <summary>A key's orientation from <paramref name="from"/> at <paramref name="t"/>: aimed at its look-at
    /// subject's eye when that subject is present, else the stored angles. Roll is always the key's.</summary>
    internal static Vector3 AimAngles(PoseKey k, Vector3 from, double t, in ShotContext ctx)
    {
        if (k.LookAtId != 0 && ctx.TryEye(k.LookAtId, t, out Vector3 eye, out _)
            && (eye - from).LengthSquared() > 1e-4f)
        {
            Vector3 aim = ViewPose.LookAt(from, eye).Angles;
            return new Vector3(aim.X, aim.Y, k.Angles.Z);
        }
        return k.Angles;
    }
}

/// <summary>[T75] One fixed pose (spec "FreeStatic"): <see cref="CinematicShot.Keys"/>[0], look-at honoured.</summary>
public sealed class StaticShotSource : IShotSource
{
    public string Name => ShotSourceNames.Static;

    public string? Validate(CinematicShot shot) => shot.Keys.Count == 1 ? null : "a static shot holds exactly one pose";

    public ShotPose? Evaluate(CinematicShot shot, in ShotContext ctx)
    {
        if (shot.Keys.Count == 0)
            return null;
        PoseKey k = shot.Keys[0];
        return new ShotPose(CinematicPathSource.KeyPose(k, k.Position, ctx.Time, ctx));
    }
}

/// <summary>
/// [T75] Watch a player (spec "Follow"): first person at the eye along the recorded view angles (format v3; the
/// body's yaw on an older demo), or a chase camera behind them, traced against the world and aimed along a smoothed
/// view direction. Stateless, unlike the interactive FollowDirector: smoothing is a moving average over the
/// recorded tick grid, recomputed from the sampler every call.
/// </summary>
public sealed class FollowShotSource : IShotSource
{
    public string Name => ShotSourceNames.Follow;

    /// <summary>Chase pitch is clamped so a subject looking at their feet does not flip the camera overhead.</summary>
    public const float ChasePitchLimit = 45f;

    public string? Validate(CinematicShot shot) => shot.SubjectId > 0 ? null : "a follow shot needs a subject";

    public ShotPose? Evaluate(CinematicShot shot, in ShotContext ctx)
    {
        if (!ctx.TryEye(shot.SubjectId, ctx.Time, out Vector3 eye, out EntityPose pose))
            return null;
        if (shot.View == FollowView.FirstPerson)
        {
            Vector3 view = ViewOf(pose);
            return new ShotPose(new ViewPose(eye, new Vector3(view.X, view.Y, 0f), shot.Fov),
                ctx.Environment.MapId(shot.SubjectId));
        }

        Vector3 forward = SmoothedForward(shot, ctx, pose);
        Vector3 angles = ViewPose.AnglesFromForwardUp(forward, Vector3.UnitZ);
        angles = new Vector3(Math.Clamp(angles.X, -ChasePitchLimit, ChasePitchLimit), angles.Y, 0f);
        Vector3 aimForward = new ViewPose(Vector3.Zero, angles).Forward;
        float distance = Math.Max(0f, shot.ChaseDistance);
        Vector3 desired = eye - aimForward * distance + new Vector3(0f, 0f, shot.ChaseHeight);
        ViewPose placed = ctx.Environment.World is { } world
            ? ChasePlacement.Place(world, eye, desired, angles, shot.Fov)
            : new ViewPose(desired, angles, shot.Fov);
        return new ShotPose(placed);
    }

    /// <summary>Where a sampled entity looks: its recorded view angles, else its body yaw (pitch 0 — a body's pitch
    /// is not where the player aimed).</summary>
    private static Vector3 ViewOf(in EntityPose pose)
        => pose.ViewAngles is { } v && IsFinite(v) ? v : new Vector3(0f, IsFinite(pose.Angles) ? pose.Angles.Y : 0f, 0f);

    /// <summary>
    /// The subject's view direction averaged over [t − window, t] (a box filter over the signal interpolated
    /// linearly between recorded ticks, so it is continuous in t and each tick is sampled once per frame and then
    /// reused). Falls back to the direction at t when there is no tick grid, no window, or no time-addressable
    /// sampler (a live sampler answers only for "now").
    /// </summary>
    private static Vector3 SmoothedForward(CinematicShot shot, in ShotContext ctx, in EntityPose now)
    {
        Vector3 at = new ViewPose(Vector3.Zero, ViewOf(now)).Forward;
        double window = shot.ChaseSmoothing;
        double dt = ctx.Environment.TickSeconds;
        if (!(window > 0) || !(dt > 0) || !ctx.Sampler.IsTimeAddressable)
            return at;
        double t = ctx.Time, from = Math.Max(0.0, t - window);
        if (!(t > from))
            return at;
        int id = ctx.Environment.MapId(shot.SubjectId);
        long j0 = (long)Math.Floor(from / dt), j1 = (long)Math.Ceiling(t / dt);
        if (j1 - j0 > 1024)
            return at; // an absurd window for this grid: not worth thousands of samples
        Vector3 sum = Vector3.Zero;
        Vector3 prev = default;
        bool havePrev = false;
        for (long j = j0; j <= j1; j++)
        {
            double tj = j * dt;
            Vector3 f = ctx.Sampler.TrySample(id, tj, out EntityPose p) ? new ViewPose(Vector3.Zero, ViewOf(p)).Forward : at;
            if (havePrev)
            {
                // The overlap of [t(j-1), t(j)] with [from, t], integrated over the linear segment between the ticks.
                double a = Math.Max(from, tj - dt), b = Math.Min(t, tj);
                if (b > a)
                {
                    float ua = (float)((a - (tj - dt)) / dt), ub = (float)((b - (tj - dt)) / dt);
                    Vector3 fa = Vector3.Lerp(prev, f, ua), fb = Vector3.Lerp(prev, f, ub);
                    sum += (fa + fb) * (float)(0.5 * (b - a));
                }
            }
            prev = f;
            havePrev = true;
        }
        return sum.LengthSquared() > 1e-12f ? Vector3.Normalize(sum) : at;
    }

    private static bool IsFinite(Vector3 v) => ShotContext.IsFinite(v);
}

/// <summary>
/// [T75] Hand the shot's time to a registered, TIME-PURE camera director (spec "Director": the auto-cam). The
/// director is evaluated as if it were running at demo time t, with the shot's subject as its follow target. An
/// interactive director (free fly, the damped follow) is refused — it cannot answer for an arbitrary t — so the
/// script never depends on what the viewer did before.
/// </summary>
public sealed class DirectorShotSource : IShotSource
{
    public string Name => ShotSourceNames.Director;

    public string? Validate(CinematicShot shot)
        => shot.Director.Length == 0 || ShotSourceRegistry.IsValidName(shot.Director) ? null : $"bad director name '{shot.Director}'";

    /// <summary>The director a shot hands its time to (<see cref="ShotSourceNames.DefaultDirector"/> when it names none).</summary>
    public static string EffectiveDirector(CinematicShot shot)
        => shot.Director.Length > 0 ? shot.Director : ShotSourceNames.DefaultDirector;

    /// <summary>
    /// [T75] A director shot that reaches a director shot source (the action camera, the default) with no subject:
    /// that source has nobody to watch, so the shot shows nothing and the script holds the shot before it. Reported
    /// instead of silently holding (integration review, 2026-12-17).
    /// </summary>
    public string? Advise(CinematicShot shot, ShotSourceRegistry sources)
    {
        string name = EffectiveDirector(shot);
        if (shot.SubjectId > 0 || !sources.TryGet(name, out IShotSource source) || source is not IDirectorShotSource)
            return null;
        return source.Validate(shot) is null ? null
            : $"the '{name}' director needs a player to watch and this shot has none, so it shows nothing "
              + "(campath_shot set <n> subject <who>)";
    }

    public ShotPose? Evaluate(CinematicShot shot, in ShotContext ctx)
    {
        string name = EffectiveDirector(shot);
        if (ctx.Environment.Directors?.Invoke(name) is not { IsTimePure: true } director)
        {
            // [T79] The host's director of that name is interactive (the registered "action" is) or absent: a source
            // that IS a time-pure director under that name answers instead (ActionShotSource), with the shot's subject.
            if (ctx.Environment.Sources.TryGet(name, out IShotSource source) && source is IDirectorShotSource)
                return source.Evaluate(shot, ctx);
            return null;
        }
        int follow = shot.SubjectId > 0 ? ctx.Environment.MapId(shot.SubjectId) : 0;
        var cc = new CameraContext(ctx.Time, 0f, ctx.Sampler, ctx.Environment.World ?? NullWorldQuery.Instance, follow);
        if (director.Evaluate(cc) is not { } pose)
            return null;
        if (shot.Fov > 0f)
            pose = pose.WithFov(shot.Fov);
        return new ShotPose(pose, director.IsFirstPerson ? follow : 0);
    }
}

/// <summary>[T75] A world with nothing in it: every trace misses, no PVS. For evaluations without a world.</summary>
public sealed class NullWorldQuery : IWorldQuery
{
    public static readonly NullWorldQuery Instance = new();
    public CameraTraceResult TraceLine(Vector3 start, Vector3 end) => CameraTraceResult.Miss(end);
    public CameraTraceResult TraceBox(Vector3 start, Vector3 mins, Vector3 maxs, Vector3 end) => CameraTraceResult.Miss(end);
    public int PointContents(Vector3 point) => 0;
    public bool HasPvs => false;
    public int LeafAt(Vector3 point) => -1;
    public int ClusterAt(Vector3 point) => -1;
    public bool ClustersVisible(int from, int to) => true;
    public bool PointsPotentiallyVisible(Vector3 a, Vector3 b) => true;
}
