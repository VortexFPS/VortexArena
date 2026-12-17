// Camera paths (T75) x action camera (T79) — the "action" shot source.
//
// Design note. T79 built the action camera twice over one simulation: an interactive director (what
// cl_camera_director action runs) and a time-pure variant (ActionCamDirector.CreateShotSource) made for this
// registry. A script names it as its own source ("source": "action", with a subject), and a Director shot whose
// host has no time-pure director of that name (the host's registered "action" is the interactive one) reaches the
// same source through DirectorShotSource (IDirectorShotSource below), so `"director": "action"`, the default, works.
//
// The time-pure variant memoizes trajectories keyed by the REFERENCES of the sampler and world it is handed: a new
// wrapper per frame throws the memo away and re-simulates up to three 20 s blocks every frame. So this source keeps
// one time-pure director per (sampler, world, subject) — the sampler weakly, so a closed replay's sampler and its
// memo go away together — and the hosts hand it stable instances: ScriptedDirector passes its DemoSampler (one per
// replay / capture binding) and the host's World property (set once), every frame. Two action shots with different
// subjects (a blend between them) each keep their own memo instead of evicting each other's on alternate calls.
//
// The time-pure answer needs a TIME-ADDRESSABLE sampler (the native replay's and the capture's DemoTimeEntitySampler):
// it is built from cold-start blocks up to 40 s before t. A "now"-only sampler (legacy .dem playback) cannot answer
// those, so a host with such a sampler hands the environment a LiveActionShots: the INTERACTIVE action camera, one
// per subject, stepped by the evaluated time as the frames go by — what `cl_camera_director action` shows over the
// same recording. That is not pure in t (it remembers the shot it holds), which is why it is a separate, opt-in path:
// over a .dem the playback itself is "now" only, so a script there is evaluated once per frame at the playhead in
// order, and a .dem capture (a fixed-step drive from a seek) steps it through the same frames in every render.
// Without a fallback (none set) a "now" sampler gets no opinion and the script holds the previous shot.
// The time-pure path is pure in (shot, t, sampler, world, settings): what CinematicScript.EvaluateAt promises, and
// what makes a --capture-script render of a native demo with action shots repeat.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using VortexArena.Net.Camera;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75 x T79] A shot source that is a time-pure camera director under a name a Director shot may also
/// name (<see cref="DirectorShotSource"/> falls back to it when the host has no time-pure director of that name).</summary>
public interface IDirectorShotSource : IShotSource
{
}

/// <summary>[T75 x T79] The action camera as a shot source (<c>"source": "action"</c>); see the file note.</summary>
public sealed class ActionShotSource : IDirectorShotSource
{
    /// <summary>Distinct (world, subject) memos kept per sampler before they are dropped wholesale (a memo, so
    /// dropping it costs time, never changes a pose).</summary>
    public const int MaxDirectorsPerSampler = 8;

    private readonly ConditionalWeakTable<IEntitySampler, Dictionary<(IWorldQuery World, int Subject), ActionCamDirector>> _directors = new();

    public string Name => ShotSourceNames.Action;

    public string? Validate(CinematicShot shot) => shot.SubjectId > 0 ? null : "an action shot needs a subject";

    public ShotPose? Evaluate(CinematicShot shot, in ShotContext ctx)
    {
        if (shot.SubjectId <= 0 || !double.IsFinite(ctx.Time))
            return null;
        int subject = ctx.Environment.MapId(shot.SubjectId);
        if (subject <= 0)
            return null;
        IWorldQuery world = ctx.Environment.World ?? NullWorldQuery.Instance;
        Func<ActionCamSettings> settings = ctx.Environment.ActionCamSettings ?? DefaultSettings;
        if (!ctx.Sampler.IsTimeAddressable)
        {
            // [T75] A "now"-only host (legacy .dem): the interactive action camera, if the host provides one.
            if (ctx.Environment.LiveActions?.Evaluate(subject, ctx.Time, ctx.Sampler, world, settings) is not { } live)
                return null;
            return new ShotPose(shot.Fov > 0f ? live.WithFov(shot.Fov) : live, 0);
        }
        ViewPose? pose;
        ActionCamDirector director = DirectorFor(ctx.Sampler, world, subject);
        lock (director) // ActionCamDirector is not thread-safe; the registry is process-wide
        {
            director.Settings = settings;
            pose = director.Evaluate(new CameraContext(ctx.Time, 0f, ctx.Sampler, world, subject));
        }
        if (pose is not { } p)
            return null;
        if (shot.Fov > 0f)
            p = p.WithFov(shot.Fov);
        return new ShotPose(p, 0);
    }

    /// <summary>The time-pure director that holds the memo for (<paramref name="sampler"/>, <paramref name="world"/>,
    /// <paramref name="subject"/>): the same instance for the same references (a test and debug aid).</summary>
    public ActionCamDirector DirectorFor(IEntitySampler sampler, IWorldQuery world, int subject)
    {
        Dictionary<(IWorldQuery, int), ActionCamDirector> perSampler = _directors.GetValue(sampler, static _ => new());
        lock (perSampler)
        {
            if (perSampler.TryGetValue((world, subject), out ActionCamDirector? d))
                return d;
            if (perSampler.Count >= MaxDirectorsPerSampler)
                perSampler.Clear();
            d = ActionCamDirector.CreateShotSource();
            perSampler[(world, subject)] = d;
            return d;
        }
    }

    private static readonly Func<ActionCamSettings> DefaultSettings = static () => Camera.ActionCamSettings.Default;
}

/// <summary>
/// [T75] The interactive action camera as the "action" shot source of a host whose sampler answers only "now" (legacy
/// <c>.dem</c> playback; see the file note). One interactive <see cref="ActionCamDirector"/> per subject, so a blend
/// between two action shots does not make one director hop between subjects every frame. Called on the host's main
/// thread, once or twice a frame, at the playhead; a timeline jump (<see cref="OnTimelineDiscontinuity"/>) makes every
/// director start again from a cold pick.
/// </summary>
public sealed class LiveActionShots
{
    /// <summary>Subjects kept before the oldest are dropped (each holds a room cache).</summary>
    public const int MaxSubjects = 8;

    private readonly Dictionary<int, ActionCamDirector> _directors = new();
    private readonly List<int> _order = new();

    /// <summary>The director that answers for <paramref name="subject"/> (a test and debug aid).</summary>
    public ActionCamDirector DirectorFor(int subject)
    {
        if (_directors.TryGetValue(subject, out ActionCamDirector? d))
            return d;
        if (_order.Count >= MaxSubjects)
        {
            _directors.Remove(_order[0]);
            _order.RemoveAt(0);
        }
        d = new ActionCamDirector(timePure: false);
        _directors[subject] = d;
        _order.Add(subject);
        return d;
    }

    /// <summary>The interactive action camera on <paramref name="subject"/> (sampler id) at <paramref name="time"/>.</summary>
    public ViewPose? Evaluate(int subject, double time, IEntitySampler sampler, IWorldQuery world, Func<ActionCamSettings> settings)
    {
        if (subject <= 0 || !double.IsFinite(time))
            return null;
        ActionCamDirector d = DirectorFor(subject);
        d.Settings = settings;
        return d.Evaluate(new CameraContext(time, 0f, sampler, world, subject));
    }

    /// <summary>A seek or restart: every director starts from a cold pick on its next evaluation.</summary>
    public void OnTimelineDiscontinuity()
    {
        foreach (ActionCamDirector d in _directors.Values)
            d.OnTimelineDiscontinuity();
    }

    /// <summary>The map changed: forget everything (rooms belong to the old level).</summary>
    public void Reset()
    {
        _directors.Clear();
        _order.Clear();
    }
}
