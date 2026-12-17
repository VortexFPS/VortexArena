// Camera paths (T75) — the camera director that plays a cinematic script (spec §5 "Scripted" mode).
//
// Design note. The director is a thin, time-pure adapter between the camera host and CinematicScript.EvaluateAt:
//
//   * Clocks. The host's CameraContext.Time is the ENTITY RENDER clock (the time remote models are drawn at). A
//     script is authored in DEMO time. DemoTimeOf maps one onto the other: the native replay maps a snapshot stamp
//     back to the demo seconds that snapshot was sampled at (DemoPlayback.DemoSecondsAtReplayTime), so the script is
//     evaluated at exactly the instant the drawn models show; the legacy .dem host already passes demo time.
//   * Samplers. A script asks about entities in demo time too. With DemoSampler set (the native replay's private,
//     time-addressable DemoTimeEntitySampler) it is asked directly, which is what makes a scripted capture
//     deterministic and lets chase smoothing look back. Without one the host's own sampler is used through a
//     constant clock shift, so a question about "demo time t" reaches it as "render time now" — right for "now",
//     clamped for anything else (the legacy session holds one instant).
//   * The shifted view is a different sampler for every distinct (inner, offset): the action shot source and the
//     time-pure action camera memoize by SAMPLER REFERENCE, so one reused wrapper whose offset changed underneath
//     them would serve trajectories computed through the old offset. A new wrapper is made whenever the inner
//     sampler or the offset changes (and reused while neither does, so the memo survives frame to frame).
//
// The pose is a pure function of (script, demo time, sampler, world). The only state is presentational: which shot
// the last frame showed, to report a Cut when a Cut shot begins, and a pending cut after a timeline jump.
using System;
using System.Collections.Generic;
using VortexArena.Net.Camera;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] Plays a <see cref="CinematicScript"/> as a camera director (<c>cl_camera_director campath</c>).</summary>
public sealed class ScriptedDirector : ICameraDirector
{
    public const string DirectorName = "campath";

    private ClockShiftSampler? _shift;
    private int _lastShot = -1;
    private bool _pendingCut;
    private int _firstPersonId;
    private int _followed;

    /// <param name="script">The script to play, read every frame (null = nothing loaded: no opinion), so edits made
    /// while previewing show on the next frame.</param>
    public ScriptedDirector(Func<CinematicScript?> script) => Script = script ?? throw new ArgumentNullException(nameof(script));

    public Func<CinematicScript?> Script { get; }

    /// <summary>Host clock → demo seconds. Null = the host clock IS demo time (legacy, tests).</summary>
    public Func<double, double>? DemoTimeOf { get; set; }

    /// <summary>A sampler that answers in DEMO time (time-addressable), used instead of the context's. Null = the
    /// context's sampler, shifted onto its own clock.</summary>
    public IEntitySampler? DemoSampler { get; set; }

    /// <summary>Recorded id → sampler id, tick grid, directors (the world comes from the context each frame).</summary>
    public CinematicEnvironment Environment { get; set; } = CinematicEnvironment.Default;

    public string Name => DirectorName;

    /// <summary>Pure in demo time: see the file note.</summary>
    public bool IsTimePure => true;

    public bool WantsCut { get; private set; }

    /// <summary>True while the shot on screen is a first-person Follow of the host's follow target — the eye's
    /// attachments then stay (legacy keeps the recorded player's viewmodel). A first-person shot of someone else is
    /// still drawn from their eye; the native replay hides that body through <see cref="FirstPersonSubject"/>.</summary>
    public bool IsFirstPerson => _firstPersonId != 0 && _firstPersonId == _followed;

    /// <summary>The sampler id whose eye the last pose sat at (a first-person Follow shot), or 0.</summary>
    public int FirstPersonSubject => _firstPersonId;

    /// <summary>The demo time the last <see cref="Evaluate"/> showed (NaN before the first).</summary>
    public double LastDemoTime { get; private set; } = double.NaN;

    /// <summary>The shot index the last <see cref="Evaluate"/> showed (−1 = none).</summary>
    public int LastShot => _lastShot;

    /// <summary>Resolve Director shots through <paramref name="core"/>'s registered, time-pure directors (never this
    /// one: a script that hands its time to itself would recurse).</summary>
    public void UseDirectorsOf(CameraDirectorCore core)
    {
        ArgumentNullException.ThrowIfNull(core);
        Environment = Environment.WithDirectors(name => core.TryGet(name, out ICameraDirector d) && d.IsTimePure && !ReferenceEquals(d, this) ? d : null);
    }

    public void Enter(in CameraContext ctx, ViewPose? from)
    {
        _lastShot = -1;
        _pendingCut = false;
    }

    public void Exit()
    {
        _firstPersonId = 0;
    }

    /// <summary>A seek: the next pose is a cut (the pose itself needs no reset — it is pure). [T75] The interactive
    /// action fallback of a "now"-only host (<see cref="CinematicEnvironment.LiveActions"/>) does keep state: it
    /// restarts from a cold pick, like the interactive action camera after a seek.</summary>
    public void OnTimelineDiscontinuity()
    {
        _pendingCut = true;
        Environment.LiveActions?.OnTimelineDiscontinuity();
    }

    /// <summary>The demo time this director evaluates for host time <paramref name="hostTime"/>.</summary>
    public double DemoTime(double hostTime) => DemoTimeOf is { } map ? map(hostTime) : hostTime;

    public ViewPose? Evaluate(in CameraContext ctx)
    {
        WantsCut = false;
        _followed = ctx.FollowedId;
        if (Script() is not { } script)
        {
            _firstPersonId = 0;
            return null;
        }
        double t = DemoTime(ctx.Time);
        LastDemoTime = t;
        IEntitySampler sampler = DemoSampler ?? ShiftedView(ctx.Sampler, ctx.Time - t);
        CinematicEnvironment env = ReferenceEquals(Environment.World, ctx.World) ? Environment : Environment.With(ctx.World);
        if (script.EvaluateAt(t, sampler, env) is not { } sample)
        {
            _firstPersonId = 0;
            return null;
        }
        bool newShot = sample.ShotIndex != _lastShot;
        bool cutShot = newShot && _lastShot >= 0 && sample.ShotIndex < script.Shots.Count
                       && !(script.Shots[sample.ShotIndex].Transition == ShotTransition.Blend && sample.Blending);
        WantsCut = _pendingCut || cutShot;
        _pendingCut = false;
        _lastShot = sample.ShotIndex;
        _firstPersonId = sample.FirstPersonId;
        return sample.Pose;
    }

    /// <summary>[T75] The host sampler through a clock offset: the same instance while (inner, offset) is unchanged, a
    /// new one when either changes, so a memo keyed by sampler reference never outlives the offset it was made with
    /// (see the file note). Internal for the regression test.</summary>
    internal IEntitySampler ShiftedView(IEntitySampler inner, double offset)
    {
        offset = double.IsFinite(offset) ? offset : 0;
        if (_shift is not { } s || !ReferenceEquals(s.Inner, inner) || s.Offset != offset)
            _shift = s = new ClockShiftSampler(inner, offset);
        return s;
    }

    /// <summary>A sampler seen through a constant clock offset: a question about time t is asked at t + offset.
    /// Immutable: a different offset is a different sampler.</summary>
    private sealed class ClockShiftSampler : IEntitySampler
    {
        private readonly IEntitySampler _inner;
        private readonly double _offset;

        public ClockShiftSampler(IEntitySampler inner, double offset)
        {
            _inner = inner;
            _offset = offset;
        }

        public IEntitySampler Inner => _inner;
        public double Offset => _offset;

        public bool IsTimeAddressable => _inner.IsTimeAddressable;

        public void GetEntities(List<CameraEntity> into) => _inner.GetEntities(into);

        public bool TrySample(int id, double time, out EntityPose pose) => _inner.TrySample(id, time + _offset, out pose);
    }
}
