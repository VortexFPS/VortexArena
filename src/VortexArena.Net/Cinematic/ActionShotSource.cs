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
// It answers only over a TIME-ADDRESSABLE sampler (the native replay's and the capture's DemoTimeEntitySampler). A
// "now"-only sampler (live, legacy .dem playback) cannot be asked about the cold-start blocks the time-pure answer
// is built from, so there it has no opinion and the script holds the previous shot, as for any shot that cannot be
// shown. Pure in (shot, t, sampler, world, settings): what CinematicScript.EvaluateAt promises, and what makes a
// --capture-script render with action shots repeat.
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
        if (shot.SubjectId <= 0 || !ctx.Sampler.IsTimeAddressable || !double.IsFinite(ctx.Time))
            return null;
        int subject = ctx.Environment.MapId(shot.SubjectId);
        if (subject <= 0)
            return null;
        IWorldQuery world = ctx.Environment.World ?? NullWorldQuery.Instance;
        Func<ActionCamSettings> settings = ctx.Environment.ActionCamSettings ?? DefaultSettings;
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
