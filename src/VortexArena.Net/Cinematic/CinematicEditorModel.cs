// Camera paths (T75 part 2) — the Godot-free half of the in-replay editor (cinematic-playback-scripts.md §7a).
//
// Design note. The overlay (game/hud/CinematicEditor.cs), the replay bar's keyframe strip and the in-world path gizmo
// draw what this file computes and do every edit through campath_* commands, so an edit made with the mouse is the
// same undoable, macroable edit a console line makes. What lives here is everything with a decision in it: where a
// marker sits on the timeline and which one a click hits, how far a dragged key may go, how a shot re-spans its keys,
// the polyline the camera will fly and the key gizmos, and the shot list's rows.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using VortexArena.Net.Camera;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] What a timeline marker stands for.</summary>
public enum TimelineMarkerKind : byte
{
    /// <summary>A keyframe (draggable to retime).</summary>
    Key,
    /// <summary>A shot boundary; <see cref="TimelineMarker.Transition"/> says whether it cuts or blends in.</summary>
    ShotStart,
}

/// <summary>[T75] One marker on the replay bar's timeline, in demo seconds.</summary>
public readonly record struct TimelineMarker(TimelineMarkerKind Kind, int Shot, int Key, double Time, bool Selected,
    ShotTransition Transition = ShotTransition.Cut, double BlendSeconds = 0);

/// <summary>
/// [T75] A keyframe drag on the timeline strip. It holds the marker it grabbed (shot.key and kind), not an index into
/// a list that a rebuild replaces, and the script revision at the press: any edit in between (a bound key adding or
/// undoing a key, a <c>demo_at</c> macro) renumbers keys, so the drag is dropped instead of retiming whatever key now
/// carries the old number. Only key markers can be dragged.
/// </summary>
public struct KeyMarkerDrag
{
    private TimelineMarker _marker;
    private int _revision;

    /// <summary>True between a press on a key marker and its release (or cancellation).</summary>
    public bool Active { get; private set; }

    /// <summary>Grab <paramref name="marker"/> at script revision <paramref name="revision"/>. False (and inactive)
    /// for a shot-start marker.</summary>
    public bool Begin(TimelineMarker marker, int revision)
    {
        Active = marker.Kind == TimelineMarkerKind.Key;
        _marker = marker;
        _revision = revision;
        return Active;
    }

    /// <summary>A rebuild at <paramref name="revision"/>: an edit since the press cancels the drag.</summary>
    public void Revalidate(int revision)
    {
        if (Active && revision != _revision)
            Active = false;
    }

    public void Cancel() => Active = false;

    /// <summary>The release: the grabbed key, or null when the drag was cancelled or the script changed since.</summary>
    public TimelineMarker? End(int revision)
    {
        bool ok = Active && revision == _revision;
        Active = false;
        return ok ? _marker : null;
    }
}

/// <summary>[T75] One row of the editor's shot list.</summary>
public readonly record struct ShotRow(int Index, string Source, double Start, double End, ShotTransition Transition,
    double BlendSeconds, int Keys, string Subject, bool ContainsScreenTime)
{
    /// <summary>"#2 follow 3 (Pika)  0:12.0–0:18.5  cut  4 keys".</summary>
    public string Label => string.Create(CultureInfo.InvariantCulture,
        $"#{Index} {Source}{(Subject.Length > 0 ? " " + Subject : "")}  {ReplayCommandParsing.FormatTime(Start)}–{ReplayCommandParsing.FormatTime(End)}"
        + $"  {(Transition == ShotTransition.Blend ? $"blend {BlendSeconds:0.##}s" : "cut")}{(Keys > 0 ? $"  {Keys} key(s)" : "")}");
}

/// <summary>[T75] A polyline of the path one cinematic shot flies, Quake space.</summary>
public sealed record PathPolyline(int Shot, IReadOnlyList<Vector3> Points);

/// <summary>[T75] One key gizmo in the world: where the key puts the camera and which way it looks.</summary>
public readonly record struct KeyGizmo(int Shot, int Key, Vector3 Position, Vector3 Forward, bool Selected);

/// <summary>[T75] The editor's decisions, Godot-free and unit-tested.</summary>
public static class CinematicEditing
{
    /// <summary>A shot's end is exclusive: a re-spanned shot runs this far past its last key so the key is reached.</summary>
    public const double MinShotSeconds = 0.001;

    /// <summary>Sample spacing of the drawn path (demo seconds) and a cap per shot, so a 10-minute recording draws in
    /// a bounded number of segments.</summary>
    public const double PathStepSeconds = 1.0 / 30;
    public const int MaxPathPointsPerShot = 2048;
    public const int MaxPathPoints = 16384;

    // ---- timeline ----

    /// <summary>Every key and shot boundary of <paramref name="script"/>, time-ordered.</summary>
    public static List<TimelineMarker> Markers(CinematicScript? script, (int Shot, int Key) selected)
    {
        var list = new List<TimelineMarker>();
        if (script is null)
            return list;
        for (int si = 0; si < script.Shots.Count; si++)
        {
            CinematicShot shot = script.Shots[si];
            list.Add(new TimelineMarker(TimelineMarkerKind.ShotStart, si, -1, shot.Start, false, shot.Transition, shot.BlendSeconds));
            for (int ki = 0; ki < shot.Keys.Count; ki++)
                list.Add(new TimelineMarker(TimelineMarkerKind.Key, si, ki, shot.Keys[ki].Time, selected == (si, ki)));
        }
        // A boundary sorts before a key at the same instant (it is drawn under it, and a click prefers the key).
        list.Sort(static (a, b) => a.Time != b.Time ? a.Time.CompareTo(b.Time) : b.Kind.CompareTo(a.Kind));
        return list;
    }

    /// <summary>Where <paramref name="t"/> sits along a timeline of <paramref name="width"/> pixels (clamped).</summary>
    public static float TimeToX(double t, double duration, float width)
        => duration > 0 && double.IsFinite(t) ? (float)(Math.Clamp(t / duration, 0, 1) * width) : 0f;

    /// <summary>The demo time under pixel <paramref name="x"/> (clamped to the demo).</summary>
    public static double XToTime(float x, double duration, float width)
        => width > 0 && duration > 0 ? Math.Clamp(x / width, 0, 1) * duration : 0;

    /// <summary>The KEY marker nearest pixel <paramref name="x"/> within <paramref name="tolerancePx"/>, preferring the
    /// selected one on a tie (so a stack of keys at one pixel can still be dragged by the one you picked); −1 = none.</summary>
    public static int HitKey(IReadOnlyList<TimelineMarker> markers, float x, double duration, float width, float tolerancePx)
    {
        int best = -1;
        float bestDistance = float.MaxValue;
        for (int i = 0; i < markers.Count; i++)
        {
            if (markers[i].Kind != TimelineMarkerKind.Key)
                continue;
            float d = Math.Abs(TimeToX(markers[i].Time, duration, width) - x);
            if (d > tolerancePx)
                continue;
            if (d < bestDistance - 0.01f || (Math.Abs(d - bestDistance) <= 0.01f && markers[i].Selected))
            {
                best = i;
                bestDistance = d;
            }
        }
        return best;
    }

    /// <summary>
    /// How far key <paramref name="key"/> of shot <paramref name="shot"/> may be dragged: not before the previous shot's
    /// end or 0, not at or past the next shot's start, never negative or beyond the format's limit. A drag cannot push
    /// one shot into another (the evaluator assumes shots in order and not overlapping).
    /// </summary>
    public static double ClampKeyTime(CinematicScript script, int shot, int key, double t)
    {
        if (!double.IsFinite(t))
            t = script.Shots[shot].Keys[key].Time;
        double lo = shot > 0 ? script.Shots[shot - 1].End : 0;
        double hi = shot + 1 < script.Shots.Count ? script.Shots[shot + 1].Start - MinShotSeconds : CinematicScriptIo.MaxTime;
        if (hi < lo)
            hi = lo;
        return Math.Clamp(t, Math.Max(0, lo), hi);
    }

    /// <summary>
    /// Re-span a cinematic shot after one of its keys moved: a boundary that sat on its first (last) key follows that
    /// key; one the author set wider is only widened, never shrunk, when a key moves past it. Clamped to the
    /// neighbouring shots. Other sources keep their range (their keys are not the shot's extent).
    /// </summary>
    public static void FitShotToKeys(CinematicScript script, int shot, bool startOnFirstKey, bool endOnLastKey)
    {
        CinematicShot s = script.Shots[shot];
        if (s.Source != ShotSourceNames.Cinematic || s.Keys.Count == 0)
            return;
        double first = s.Keys[0].Time, last = s.Keys[^1].Time + MinShotSeconds;
        double start = startOnFirstKey ? first : Math.Min(s.Start, first);
        double end = endOnLastKey ? last : Math.Max(s.End, last);
        double lo = shot > 0 ? script.Shots[shot - 1].End : 0;
        double hi = shot + 1 < script.Shots.Count ? script.Shots[shot + 1].Start : double.PositiveInfinity;
        s.Start = Math.Max(lo, start);
        s.End = Math.Max(s.Start + MinShotSeconds, Math.Min(hi, end));
    }

    /// <summary>Whether a cinematic shot's start (end) currently sits on its first (last) key.</summary>
    public static (bool Start, bool End) WrapsKeys(CinematicShot s)
        => s.Keys.Count == 0
            ? (false, false)
            : (Math.Abs(s.Start - s.Keys[0].Time) < 1e-6, Math.Abs(s.End - (s.Keys[^1].Time + MinShotSeconds)) < 1e-6);

    // ---- shot list ----

    public static List<ShotRow> ShotRows(CinematicScript? script, double screenTime, Func<int, string> describeSubject)
    {
        var rows = new List<ShotRow>();
        if (script is null)
            return rows;
        for (int i = 0; i < script.Shots.Count; i++)
        {
            CinematicShot s = script.Shots[i];
            string subject = s.SubjectId > 0 ? describeSubject(s.SubjectId)
                : s.Source == ShotSourceNames.Director && s.Director.Length > 0 ? s.Director : "";
            rows.Add(new ShotRow(i, s.Source, s.Start, s.End, s.Transition, s.BlendSeconds, s.Keys.Count, subject,
                s.Contains(screenTime)));
        }
        return rows;
    }

    /// <summary>The console line the shot list's cut/blend switch runs for shot <paramref name="shot"/>.</summary>
    public static string ToggleTransitionCommand(int shot) => $"campath_shot toggle {shot}";

    // ---- the path in the world ----

    /// <summary>
    /// The polyline each cinematic shot flies, sampled every <see cref="PathStepSeconds"/> of demo time between its
    /// first and last key inside the shot (positions only: a look-at changes where a key looks, not where it is), and a
    /// gizmo per key of every keyed shot. Bounded by <see cref="MaxPathPointsPerShot"/> and <see cref="MaxPathPoints"/>.
    /// </summary>
    public static (List<PathPolyline> Paths, List<KeyGizmo> Keys) PathGeometry(CinematicScript? script, (int Shot, int Key) selected)
    {
        var paths = new List<PathPolyline>();
        var gizmos = new List<KeyGizmo>();
        if (script is null)
            return (paths, gizmos);
        int budget = MaxPathPoints;
        for (int si = 0; si < script.Shots.Count; si++)
        {
            CinematicShot shot = script.Shots[si];
            for (int ki = 0; ki < shot.Keys.Count; ki++)
            {
                PoseKey k = shot.Keys[ki];
                gizmos.Add(new KeyGizmo(si, ki, k.Position, VortexArena.Common.Math.QMath.Forward(k.Angles), selected == (si, ki)));
            }
            if (shot.Source != ShotSourceNames.Cinematic || shot.Keys.Count < 2 || budget <= 1)
                continue;
            double from = Math.Max(shot.Start, shot.Keys[0].Time);
            double to = Math.Min(shot.End, shot.Keys[^1].Time);
            if (!(to > from))
                continue;
            int n = (int)Math.Min(Math.Min(Math.Ceiling((to - from) / PathStepSeconds), MaxPathPointsPerShot), budget - 1);
            n = Math.Max(n, 1);
            var ctx = new ShotContext(from, EmptyEntitySampler.Instance, CinematicEnvironment.Default, script, si);
            var points = new List<Vector3>(n + 1);
            for (int i = 0; i <= n; i++)
            {
                double t = from + (to - from) * i / n;
                if (CinematicPathSource.EvaluatePath(shot.Keys, t, ctx) is { } p)
                    points.Add(p.Origin);
            }
            budget -= points.Count;
            if (points.Count >= 2)
                paths.Add(new PathPolyline(si, points));
        }
        return (paths, gizmos);
    }
}
