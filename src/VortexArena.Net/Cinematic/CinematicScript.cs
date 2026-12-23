// Camera paths (T75) — the playback-script data model and its pure evaluator.
//
// Design note (planning/specs/cinematic-playback-scripts.md §3-§4). A script is a list of SHOTS over the demo
// timeline; each shot has a SOURCE that turns a demo time into a camera pose (a keyframed path, a player's eye or
// back, a fixed pose, another camera director) and a transition in (Cut or Blend). EvaluateAt(t, sampler) is a pure
// function of (script, t, sampler, world): no state survives between calls, so the same t always gives the same
// pose whatever was evaluated before it — what makes a scripted video capture bit-reproducible and a seek free of
// "the camera remembers where it was" artefacts. Entities are named by their RECORDED id (the demo roster's net id;
// a legacy .dem's entity number); the host maps that onto the id its sampler uses (CinematicEnvironment.MapId).
//
// Shot sources are looked up by name in a ShotSourceRegistry (CinematicShotSources.cs) rather than switched on an
// enum, so the action camera (T79) — or anything else — plugs in by registering a source, with no change here.
using System;
using System.Collections.Generic;
using System.Numerics;
using VortexArena.Net.Camera;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] How a shot is entered from the one before it.</summary>
public enum ShotTransition : byte
{
    /// <summary>Instant: the new shot's pose lands on its first frame (and the director reports a cut).</summary>
    Cut = 0,

    /// <summary>Cross-fade from the previous shot over <see cref="CinematicShot.BlendSeconds"/>.</summary>
    Blend = 1,
}

/// <summary>[T75] Where a Follow shot puts the camera.</summary>
public enum FollowView : byte
{
    /// <summary>At the subject's eye, looking where it looked (format v3 recorded view angles; body yaw otherwise).</summary>
    FirstPerson = 0,

    /// <summary>Behind and above the subject, traced so it never rests in a wall.</summary>
    Chase = 1,
}

/// <summary>
/// [T75] One camera keyframe, in Quake space (the convention of <see cref="ViewPose"/>, FirstPersonView, viewpos).
/// </summary>
public sealed class PoseKey
{
    /// <summary>Demo time, seconds from the demo's first frame (the replay playhead's clock).</summary>
    public double Time;

    /// <summary>Camera origin, Quake map units.</summary>
    public Vector3 Position;

    /// <summary>View angles (pitch, yaw, roll) in degrees; positive pitch looks down.</summary>
    public Vector3 Angles;

    /// <summary>Horizontal 4:3 fov in degrees (the <c>fov</c> cvar unit); 0 = the viewer's own.</summary>
    public float Fov;

    /// <summary>The pacing of the segment that leaves this key.</summary>
    public KeyEase Ease;

    /// <summary>Recorded id of an entity to aim at (its eye), overriding <see cref="Angles"/> while it is present at
    /// the evaluated time; 0 = use the stored angles. <see cref="Angles"/> stays the fallback (roll is kept).</summary>
    public int LookAtId;

    public PoseKey Clone() => (PoseKey)MemberwiseClone();

    public ViewPose ToPose() => new(Position, Angles, Fov);
}

/// <summary>[T75] One shot: a time span, how it is entered, and the source that produces its poses.</summary>
public sealed class CinematicShot
{
    /// <summary>Demo seconds this shot starts at (inclusive).</summary>
    public double Start;

    /// <summary>Demo seconds this shot ends at (exclusive; the next shot may start exactly here).</summary>
    public double End;

    public ShotTransition Transition = ShotTransition.Cut;

    /// <summary>Cross-fade length for <see cref="ShotTransition.Blend"/>, seconds of demo time.</summary>
    public double BlendSeconds;

    /// <summary>The shot source's registered name (<see cref="ShotSourceNames"/> or a plugged-in source).</summary>
    public string Source = ShotSourceNames.Cinematic;

    /// <summary>The keyframes of a <see cref="ShotSourceNames.Cinematic"/> shot (ascending time), or the single pose
    /// of a <see cref="ShotSourceNames.Static"/> one.</summary>
    public List<PoseKey> Keys = new();

    /// <summary>Recorded id of the shot's subject: the player a Follow shot watches, the follow target handed to a
    /// Director shot. 0 = none.</summary>
    public int SubjectId;

    public FollowView View = FollowView.Chase;

    /// <summary>Fov of a Follow or Director shot (0 = the viewer's own).</summary>
    public float Fov;

    /// <summary>Chase placement: units behind the subject's eye, and lift above it (FollowDirector's defaults).</summary>
    public float ChaseDistance = DefaultChaseDistance;
    public float ChaseHeight = DefaultChaseHeight;

    /// <summary>Chase aim smoothing: the window (demo seconds) the subject's view direction is averaged over, so a
    /// recorded flick of the mouse does not whip the chase camera. 0 = follow the view exactly.</summary>
    public float ChaseSmoothing = DefaultChaseSmoothing;

    /// <summary>The camera director a <see cref="ShotSourceNames.Director"/> shot hands the time to.</summary>
    public string Director = "";

    /// <summary>Free-form parameters for a plugged-in source (kept verbatim through load/save).</summary>
    public Dictionary<string, string> Params = new(StringComparer.Ordinal);

    public const float DefaultChaseDistance = 160f;
    public const float DefaultChaseHeight = 24f;
    public const float DefaultChaseSmoothing = 0.3f;

    /// <summary>Whether <paramref name="t"/> lies in [<see cref="Start"/>, <see cref="End"/>).</summary>
    public bool Contains(double t) => t >= Start && t < End;

    public CinematicShot Clone()
    {
        var c = (CinematicShot)MemberwiseClone();
        c.Keys = new List<PoseKey>(Keys.Count);
        foreach (PoseKey k in Keys)
            c.Keys.Add(k.Clone());
        c.Params = new Dictionary<string, string>(Params, StringComparer.Ordinal);
        return c;
    }

    /// <summary>Re-sort the keys by time (stable), after an edit that may have reordered them.</summary>
    public void SortKeys() => Keys.Sort(static (a, b) => a.Time.CompareTo(b.Time));
}

/// <summary>[T75] What a script is bound to: the demo it was authored over (spec §8 "Binding &amp; validation").</summary>
public sealed class CinematicDemoBinding
{
    /// <summary>The demo's file NAME (not path): scripts travel with demos between machines.</summary>
    public string File = "";

    /// <summary><c>xgd</c> (native) or <c>dem</c> (a legacy DarkPlaces recording).</summary>
    public string Kind = "xgd";

    /// <summary>The demo header's build parity (native only; 0 = unknown).</summary>
    public uint BuildParity;

    /// <summary>The demo's length in seconds (0 = unknown).</summary>
    public double DurationSeconds;

    /// <summary>The demo's length in recorded ticks (native only; 0 = unknown).</summary>
    public long DurationTicks;

    public CinematicDemoBinding Clone() => (CinematicDemoBinding)MemberwiseClone();
}

/// <summary>[T75] The result of one evaluation.</summary>
public readonly record struct CinematicSample(
    ViewPose Pose,
    int ShotIndex,
    bool Blending,
    int FirstPersonId);

/// <summary>
/// [T75] Everything besides the script and the sampler an evaluation may consult. Immutable per evaluation; a
/// host builds one and reuses it.
/// </summary>
public sealed class CinematicEnvironment
{
    public static readonly CinematicEnvironment Default = new();

    /// <summary>The shot sources by name.</summary>
    public ShotSourceRegistry Sources { get; init; } = ShotSourceRegistry.Default;

    /// <summary>Static-world traces for chase placement (null = no collision: the chase camera is not pulled in).</summary>
    public IWorldQuery? World { get; init; }

    /// <summary>Recorded id → the sampler's id (the native replay offsets recorded players; legacy is identity).</summary>
    public Func<int, int> MapId { get; init; } = static id => id;

    /// <summary>Registered, TIME-PURE camera directors a Director shot may hand its time to (null = none).</summary>
    public Func<string, ICameraDirector?>? Directors { get; init; }

    /// <summary>
    /// The recorded tick period, for chase smoothing over a time-addressable sampler (the average is taken over the
    /// recorded tick grid, so it moves continuously with t and reuses samples between frames). 0 = no grid: the
    /// chase aims along the subject's view at t only.
    /// </summary>
    public double TickSeconds { get; init; }

    /// <summary>Xonotic PL_VIEW_OFS z: the eye above a player's origin (FollowDirector.EyeHeight).</summary>
    public float EyeHeight { get; init; } = 35f;

    /// <summary>[T79] The action camera's tunables for "action" shots (the game wires the <c>cl_actioncam_*</c> cvars,
    /// as for the interactive director, so preview and capture agree). Null = <see cref="Camera.ActionCamSettings.Default"/>.</summary>
    public Func<ActionCamSettings>? ActionCamSettings { get; init; }

    /// <summary>[T75] The interactive action camera a "now"-only host (legacy <c>.dem</c> playback) answers "action"
    /// shots with, since the time-pure one needs a time-addressable sampler (<see cref="LiveActionShots"/>). Null =
    /// none: over a "now" sampler an action shot then has no opinion and the script holds the shot before it.
    /// Native hosts leave it null — their sampler is time-addressable and the time-pure answer is the one that
    /// matches a capture.</summary>
    public LiveActionShots? LiveActions { get; init; }

    // Every With* lists every member: an environment is immutable once built (init-only), and a member left out of
    // one of these would silently drop it for the frames that environment is used for.

    public CinematicEnvironment With(IWorldQuery? world) => new()
    {
        Sources = Sources, World = world, MapId = MapId, Directors = Directors, TickSeconds = TickSeconds,
        EyeHeight = EyeHeight, ActionCamSettings = ActionCamSettings, LiveActions = LiveActions,
    };

    /// <summary>[T79] This environment with <paramref name="settings"/> as the action camera's tunables.</summary>
    public CinematicEnvironment WithActionCamSettings(Func<ActionCamSettings>? settings) => new()
    {
        Sources = Sources, World = World, MapId = MapId, Directors = Directors, TickSeconds = TickSeconds,
        EyeHeight = EyeHeight, ActionCamSettings = settings, LiveActions = LiveActions,
    };

    /// <summary>[T75] This environment with <paramref name="directors"/> as the time-pure directors a Director shot may use.</summary>
    public CinematicEnvironment WithDirectors(Func<string, ICameraDirector?>? directors) => new()
    {
        Sources = Sources, World = World, MapId = MapId, Directors = directors, TickSeconds = TickSeconds,
        EyeHeight = EyeHeight, ActionCamSettings = ActionCamSettings, LiveActions = LiveActions,
    };

    /// <summary>[T75] This environment with <paramref name="live"/> as the interactive action fallback.</summary>
    public CinematicEnvironment WithLiveActions(LiveActionShots? live) => new()
    {
        Sources = Sources, World = World, MapId = MapId, Directors = Directors, TickSeconds = TickSeconds,
        EyeHeight = EyeHeight, ActionCamSettings = ActionCamSettings, LiveActions = live,
    };
}

/// <summary>
/// [T75] A playback script: a demo binding and an ordered list of non-overlapping shots. Mutable for editing (the
/// console commands and, later, the editor change it in place); <see cref="EvaluateAt"/> only reads it.
/// </summary>
public sealed class CinematicScript
{
    /// <summary>The schema this build writes (and the newest it reads).</summary>
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion = CurrentSchemaVersion;
    public string Name = "";
    public string Notes = "";
    public CinematicDemoBinding Demo = new();

    /// <summary>Ascending <see cref="CinematicShot.Start"/>, non-overlapping (<c>End ≤ next.Start</c>).</summary>
    public List<CinematicShot> Shots = new();

    /// <summary>Demo seconds of the first shot's start (0 for an empty script).</summary>
    public double StartTime => Shots.Count == 0 ? 0 : Shots[0].Start;

    /// <summary>Demo seconds of the last shot's end (0 for an empty script).</summary>
    public double EndTime => Shots.Count == 0 ? 0 : Shots[^1].End;

    public CinematicScript Clone()
    {
        var c = (CinematicScript)MemberwiseClone();
        c.Demo = Demo.Clone();
        c.Shots = new List<CinematicShot>(Shots.Count);
        foreach (CinematicShot s in Shots)
            c.Shots.Add(s.Clone());
        return c;
    }

    /// <summary>The index of the shot that governs <paramref name="t"/>: the last one starting at or before it (it may
    /// already have ended: a gap holds the shot before it). −1 before the first shot or for an empty script.</summary>
    public int ShotIndexAt(double t)
    {
        int lo = 0, hi = Shots.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (Shots[mid].Start <= t)
            {
                found = mid;
                lo = mid + 1;
            }
            else
                hi = mid - 1;
        }
        return found;
    }

    /// <summary>
    /// The camera at demo time <paramref name="t"/>, or null when no shot can produce one (an empty script, or every
    /// shot's subject absent). Pure: depends only on this script, <paramref name="t"/>, what
    /// <paramref name="sampler"/> answers and <paramref name="env"/> — never on earlier calls.
    /// <list type="bullet">
    /// <item>Before the first shot the first shot is shown at its start; in a gap between shots, and after the last,
    /// the shot before is held at its end (spec §4.1).</item>
    /// <item>A shot whose source has no pose (a Follow subject not in the demo at t, an unknown source, a Director
    /// that is not registered) falls back to the nearest shot that has one: earlier shots held at their end first,
    /// then later ones at their start — so the camera never goes blank in the middle of a script.</item>
    /// <item>Within the blend window of a <see cref="ShotTransition.Blend"/> shot both the previous shot and this
    /// one are evaluated at t and cross-faded (lerp position, slerp orientation, lerp fov, smoothstep weight).</item>
    /// </list>
    /// </summary>
    public CinematicSample? EvaluateAt(double t, IEntitySampler sampler, CinematicEnvironment? env = null)
    {
        ArgumentNullException.ThrowIfNull(sampler);
        env ??= CinematicEnvironment.Default;
        if (Shots.Count == 0 || !double.IsFinite(t))
            return null;

        int index = ShotIndexAt(t);
        double at = t;
        if (index < 0)
        {
            index = 0;
            at = Shots[0].Start;
        }
        else if (t >= Shots[index].End)
            at = HoldTime(Shots[index]);

        if (EvaluateShot(index, at, sampler, env) is not { } current)
            return Fallback(index, sampler, env);

        CinematicShot shot = Shots[index];
        if (index > 0 && shot.Transition == ShotTransition.Blend && shot.BlendSeconds > 0
            && at >= shot.Start && at < shot.Start + shot.BlendSeconds)
        {
            // The outgoing shot keeps running through the blend (its source evaluated at the same t), which for a
            // path or a fixed pose is the spec's "held at its end" and for a Follow shot keeps the subject moving.
            // After a gap the outgoing side is the pose the gap held.
            CinematicShot prev = Shots[index - 1];
            double prevAt = prev.End < shot.Start ? HoldTime(prev) : at;
            if (EvaluateShot(index - 1, prevAt, sampler, env) is { } from)
            {
                float w = ViewPose.SmoothStep((float)((at - shot.Start) / shot.BlendSeconds));
                return new CinematicSample(ViewPose.Blend(from.Pose, current.Pose, w), index, true, 0);
            }
        }
        return new CinematicSample(current.Pose, index, false, current.FirstPersonId);
    }

    /// <summary>The instant a shot is held at once it has ended: just inside its end, so a source that is defined on
    /// [Start, End) still answers. For a zero-length shot, its start.</summary>
    private static double HoldTime(CinematicShot s) => s.End > s.Start ? Math.Max(s.Start, Math.BitDecrement(s.End)) : s.Start;

    private ShotPose? EvaluateShot(int index, double t, IEntitySampler sampler, CinematicEnvironment env)
    {
        CinematicShot shot = Shots[index];
        if (!env.Sources.TryGet(shot.Source, out IShotSource source))
            return null;
        return source.Evaluate(shot, new ShotContext(t, sampler, env, this, index));
    }

    private CinematicSample? Fallback(int index, IEntitySampler sampler, CinematicEnvironment env)
    {
        for (int i = index - 1; i >= 0; i--)
            if (EvaluateShot(i, HoldTime(Shots[i]), sampler, env) is { } p)
                return new CinematicSample(p.Pose, i, false, p.FirstPersonId);
        for (int i = index + 1; i < Shots.Count; i++)
            if (EvaluateShot(i, Shots[i].Start, sampler, env) is { } p)
                return new CinematicSample(p.Pose, i, false, p.FirstPersonId);
        return null;
    }

    // =====================================================================================
    //  Editing helpers (used by the console commands and the recorder)
    // =====================================================================================

    /// <summary>
    /// Insert <paramref name="shot"/> and carve its span out of the shots already there: a shot it covers entirely is
    /// removed, one it overlaps is trimmed, one that contains it is split around it (both halves keep their keys, so
    /// a path cut in two still interpolates toward its far keys). Returns the new shot's index.
    /// </summary>
    public int InsertShot(CinematicShot shot)
    {
        ArgumentNullException.ThrowIfNull(shot);
        double s = shot.Start, e = shot.End;
        var kept = new List<CinematicShot>(Shots.Count + 2);
        foreach (CinematicShot old in Shots)
        {
            if (old.End <= s || old.Start >= e)
            {
                kept.Add(old);
                continue;
            }
            if (old.Start < s)
            {
                CinematicShot head = old.Clone();
                head.End = s;
                kept.Add(head);
            }
            if (old.End > e)
            {
                CinematicShot tail = old.Clone();
                tail.Start = e;
                // The tail is entered from the new shot: a cut unless the author asks for a blend.
                tail.Transition = ShotTransition.Cut;
                tail.BlendSeconds = 0;
                kept.Add(tail);
            }
        }
        kept.Add(shot);
        kept.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        Shots = kept;
        return Shots.IndexOf(shot);
    }
}
