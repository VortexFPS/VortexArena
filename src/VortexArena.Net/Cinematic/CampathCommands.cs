// Camera paths (T75) — the scripting API: the campath_* console commands, Godot-free.
//
// Design note. Every authoring action is a plain console command with positional arguments and a one-line reply,
// so it binds to a key, goes into an alias or a cfg, and runs from `demo_at <t> "<command>"` at a demo time — the
// owner's "paths macroable / scriptable" request (plan §0, 2026-12-16 "Path API"). The commands edit a
// CampathSession (the script being authored, where it lives, the flight recorder) through an ICampathHost, which
// is all a game needs to provide: the native replay (NetGame.Campath.cs) and the legacy .dem playback
// (LegacyGame.Campath.cs) implement it over their own timeline, camera and roster, so a macro means the same thing
// over either. Times accept everything demo_seek does (seconds, m:ss, +rel/-rel, pct%) plus "now"; a leading sign
// is relative to the moment the command runs (to the key's own time for `campath_key move`).
//
// Entities are named by recorded id (the roster's net id; a .dem's entity number) or by player name — the host
// resolves either, and the script stores the recorded id.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using VortexArena.Net.Camera;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Cinematic;

/// <summary>[T75] What the campath commands need from the game that plays the demo.</summary>
public interface ICampathHost
{
    /// <summary>The playing timeline (null = not playing a demo).</summary>
    IReplayTimeline? Timeline { get; }

    /// <summary>The demo time of what is on screen now (the native replay's drawn snapshot, not the playhead that
    /// runs a snapshot ahead of it) — the time a key added "now" gets.</summary>
    double ScreenTime { get; }

    /// <summary>The camera pose presented this frame (null before the camera exists).</summary>
    ViewPose? CameraPose { get; }

    /// <summary>Place the editing camera (free fly continues from it). False with a reason when it cannot.</summary>
    bool PlaceCamera(ViewPose pose, out string? error);

    /// <summary>The demo being played, as a script binds to it.</summary>
    CinematicDemoBinding PlayingDemo { get; }

    /// <summary>Resolve a player by recorded id or name.</summary>
    bool TryResolveSubject(string who, out int recordedId, out string? error);

    /// <summary>A recorded id for display ("3 (Pika)").</summary>
    string DescribeSubject(int recordedId);

    /// <summary>Where bare script names are read and written (created on save).</summary>
    string ScriptsDirectory { get; }

    /// <summary>True while the scripted director drives the view.</summary>
    bool Previewing { get; }

    /// <summary>Hand the view to the scripted director (true) or back to the editing camera (false).</summary>
    void SetPreview(bool on);

    /// <summary>The shot sources this host knows (for validation and <c>campath_shot add</c>).</summary>
    ShotSourceRegistry Sources { get; }

    /// <summary>[T75] The demo's players for the editor's picker and <c>campath_players</c>: recorded ids, names,
    /// colours, and whether the sampler has them at the screen time. Empty when the host cannot tell.</summary>
    IReadOnlyList<CampathPlayer> ListPlayers() => Array.Empty<CampathPlayer>();

    /// <summary>[T75] The recorded id of the player the camera follows now (0 = nobody): the subject a
    /// <c>campath_shot add director</c> with no player gets.</summary>
    int FollowedSubject => 0;
}

/// <summary>
/// [T75] The script being authored and the flight recorder. One per playing demo; the scripted director reads
/// <see cref="Script"/> every frame, so edits show at once while previewing.
/// </summary>
public sealed class CampathSession
{
    /// <summary>Recorder cap: about 55 minutes at 60 Hz. Recording stops accepting samples past it.</summary>
    public const int MaxRecordedSamples = 200_000;

    public CinematicScript? Script { get; set; }

    /// <summary>The file the script was loaded from or last saved to (null = never saved).</summary>
    public string? Path { get; set; }

    private bool _dirty;

    /// <summary>Unsaved edits. Setting it true counts an edit (<see cref="Revision"/>).</summary>
    public bool Dirty
    {
        get => _dirty;
        set
        {
            _dirty = value;
            if (value)
                Revision++;
        }
    }

    /// <summary>[T75] Counts edits, file changes and undo/redo steps: the editor overlay and the path
    /// gizmo rebuild what they draw when it changes instead of diffing the script every frame.</summary>
    public int Revision { get; private set; }

    /// <summary>Bump <see cref="Revision"/> without an edit (undo, redo, a load).</summary>
    public void Touch() => Revision++;

    /// <summary>A shot pinned with <c>campath_shot select</c> (−1 = the shot at the playhead).</summary>
    public int SelectedShot { get; set; } = -1;

    /// <summary>[T75] The keyframe the editor has selected (<c>campath_select</c>; the <c>sel</c> key reference), or
    /// (−1, −1). Checked against the script whenever it is used, so a stale selection is simply "none".</summary>
    public (int Shot, int Key) SelectedKey { get; set; } = (-1, -1);

    /// <summary>[T75] Undo/redo of every edit a campath command made (<c>campath_undo</c>, <c>campath_redo</c>).</summary>
    public CampathHistory History { get; } = new();

    /// <summary>[T75] The <c>campath_new</c>/<c>campath_load</c> line that was refused because it would drop unsaved
    /// edits; running the same line again goes ahead. Any other command forgets it.</summary>
    internal string? PendingDiscard { get; set; }

    private readonly List<PathSample> _samples = new();

    public bool Recording { get; private set; }
    public double RecordHz { get; private set; }
    public bool RecorderFull { get; private set; }
    public IReadOnlyList<PathSample> RecordedSamples => _samples;

    public void StartRecording(double hz)
    {
        _samples.Clear();
        RecordHz = Math.Clamp(double.IsFinite(hz) ? hz : 30, 1, 120);
        Recording = true;
        RecorderFull = false;
    }

    /// <summary>Stop and hand over the samples (the session keeps none).</summary>
    public List<PathSample> StopRecording()
    {
        Recording = false;
        var taken = new List<PathSample>(_samples);
        _samples.Clear();
        return taken;
    }

    /// <summary>
    /// One rendered frame while recording: keep the presented pose when the demo has advanced at least one sample
    /// period since the last kept sample (paused = nothing new). A jump back in demo time drops what was recorded
    /// from there on — re-flying a stretch replaces it, like a punch-in on a tape.
    /// </summary>
    public void Tick(double demoTime, ViewPose? pose)
    {
        if (!Recording || pose is not { } p || !double.IsFinite(demoTime) || !Finite(p.Origin) || !Finite(p.Angles))
            return;
        if (_samples.Count > 0 && demoTime < _samples[^1].Time - 1e-9)
        {
            int keep = _samples.Count;
            while (keep > 0 && _samples[keep - 1].Time >= demoTime)
                keep--;
            _samples.RemoveRange(keep, _samples.Count - keep);
        }
        if (_samples.Count > 0 && demoTime - _samples[^1].Time < 1.0 / RecordHz - 1e-9)
            return;
        if (_samples.Count >= MaxRecordedSamples)
        {
            RecorderFull = true;
            return;
        }
        _samples.Add(new PathSample(demoTime, p.Origin, p.Angles, p.HasFov ? p.Fov : 0f));
    }

    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}

/// <summary>
/// [T75] Undo and redo for camera-path edits. Every campath command that changed the script (or replaced it: new,
/// load) pushes the state from before it, so an edit made from the console, a bind, a <c>demo_at</c> macro or the
/// editor overlay undoes the same way. Snapshots are deep clones; the history is bounded by step count and by the
/// keyframes it holds (a baked flight recording can be 100 000 keys).
/// </summary>
public sealed class CampathHistory
{
    public const int MaxSteps = 100;
    public const int MaxHeldKeys = 1_000_000;

    internal sealed record Snapshot(CinematicScript? Script, string? Path, bool Dirty, int SelectedShot, string Label)
    {
        public int Keys => Script is null ? 0 : CountKeys(Script);
    }

    private readonly List<Snapshot> _undo = new();
    private readonly List<Snapshot> _redo = new();

    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    /// <summary>What <c>campath_undo</c> would undo (the label of the command), or null.</summary>
    public string? NextUndo => _undo.Count > 0 ? _undo[^1].Label : null;
    public string? NextRedo => _redo.Count > 0 ? _redo[^1].Label : null;

    internal static Snapshot Capture(CampathSession session, string label)
        => new(session.Script?.Clone(), session.Path, session.Dirty, session.SelectedShot, label);

    internal void Push(Snapshot before)
    {
        _undo.Add(before);
        _redo.Clear();
        Trim(_undo);
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }

    /// <summary>The script was saved: every other state in the history now differs from the file.</summary>
    public void MarkAllDirty()
    {
        for (int i = 0; i < _undo.Count; i++)
            _undo[i] = _undo[i] with { Dirty = true };
        for (int i = 0; i < _redo.Count; i++)
            _redo[i] = _redo[i] with { Dirty = true };
    }

    /// <summary>Restore the state before the last edit. Returns the undone command's label, or null.</summary>
    public string? Undo(CampathSession session) => Step(session, _undo, _redo);

    public string? Redo(CampathSession session) => Step(session, _redo, _undo);

    private static string? Step(CampathSession session, List<Snapshot> from, List<Snapshot> to)
    {
        if (from.Count == 0)
            return null;
        Snapshot target = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(Capture(session, target.Label));
        Trim(to);
        session.Script = target.Script?.Clone();
        session.Path = target.Path;
        session.Dirty = target.Dirty;
        session.SelectedShot = target.SelectedShot;
        session.SelectedKey = (-1, -1);
        session.Touch();
        return target.Label;
    }

    private static void Trim(List<Snapshot> list)
    {
        while (list.Count > MaxSteps)
            list.RemoveAt(0);
        long keys = 0;
        foreach (Snapshot s in list)
            keys += s.Keys;
        while (list.Count > 1 && keys > MaxHeldKeys)
        {
            keys -= list[0].Keys;
            list.RemoveAt(0);
        }
    }

    private static int CountKeys(CinematicScript s)
    {
        int n = 0;
        foreach (CinematicShot shot in s.Shots)
            n += shot.Keys.Count;
        return n;
    }
}

/// <summary>[T75] The campath_* console commands (shared by every host). Godot-free, so every reply is tested.</summary>
public static class CampathCommands
{
    public const double DefaultRecordHz = 30;

    /// <summary>Every command <see cref="Run"/> answers, with its one-line help.</summary>
    public static readonly IReadOnlyList<(string Name, string Help)> All = new[]
    {
        ("campath_new", "campath_new [name] — start a new camera-path script bound to the playing demo"),
        ("campath_load", "campath_load <name|path> — load a .xgcs camera-path script (bare names from demos/scripts/)"),
        ("campath_save", "campath_save [name|path] — save the script (.xgcs; to where it was loaded from by default)"),
        ("campath_list", "campath_list — list the camera-path scripts in demos/scripts/"),
        ("campath_info", "campath_info [shot] — the script's shots, or one shot's keyframes"),
        ("campath_key", "campath_key add [t x y z pitch yaw [roll] [fov]] | insert <key> | delete <key> | move <key> <time> | set <key> [here|pos x y z|ang p y [r]|fov f|ease e|lookat who|none|time t]… — edit keyframes (key = n in the current shot, or shot.n)"),
        ("campath_shot", "campath_shot add <cinematic|static|follow <who> [chase|firstperson]|action <who>|director [name] [who]> [from t] [to t] | delete <n> | cut [n] | blend <seconds> [n] | toggle [n] | range <n> <from> <to> | set <n> <subject|view|fov|distance|height|smoothing|director|lookat> <value> | select <n|auto> — edit shots"),
        ("campath_play", "campath_play [start|<time>] — preview the script (from its start, or a time); campath_stop ends the preview"),
        ("campath_stop", "campath_stop — stop previewing: back to the camera chosen before campath_play"),
        ("campath_record", "campath_record [hz] | stop [posTolerance] [angleTolerance] | cancel — record the camera while you fly, then bake it into keyframes"),
        ("campath_goto", "campath_goto <key>|shot <n> — pause, seek to a keyframe (or shot start) and put the camera at its pose"),
        ("campath_select", "campath_select <key>|next|prev|none — select a keyframe (then 'sel' names it: campath_key delete sel)"),
        ("campath_players", "campath_players — the demo's players (recorded id, name; * = in view at the playhead), for follow/action shots and look-at"),
        ("campath_rename", "campath_rename <name> <newname> — rename a camera-path script file in demos/scripts/ (never over another file)"),
        ("campath_undo", "campath_undo — undo the last camera-path edit"),
        ("campath_redo", "campath_redo — redo the last undone camera-path edit"),
    };

    /// <summary>[T75] Commands that may change the script: the state before them goes on the undo history.</summary>
    private static readonly HashSet<string> Editing = new(StringComparer.OrdinalIgnoreCase)
    {
        "campath_new", "campath_load", "campath_key", "campath_shot", "campath_record",
    };

    private static readonly HashSet<string> Names = BuildNames();

    private static HashSet<string> BuildNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string n, _) in All)
            set.Add(n);
        return set;
    }

    /// <summary>Whether <paramref name="name"/> is one of <see cref="All"/>.</summary>
    public static bool IsCampathCommand(string name) => Names.Contains(name);

    /// <summary>Run one command. Returns false when <paramref name="argv"/>[0] is not a campath command.</summary>
    public static bool Run(IReadOnlyList<string> argv, ICampathHost host, CampathSession session, Action<string> print)
    {
        ArgumentNullException.ThrowIfNull(argv);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(print);
        if (argv.Count == 0 || !IsCampathCommand(argv[0]))
            return false;
        var a = new Args(argv);
        string name = argv[0].ToLowerInvariant();
        if (name is not ("campath_new" or "campath_load"))
            session.PendingDiscard = null;
        // [T75] Undo: the state before any command that may edit. Pushed only when it did edit (Dirty was set, or the
        // script was replaced), so a refused or read-only command leaves the history alone.
        CampathHistory.Snapshot? before = Editing.Contains(name) ? CampathHistory.Capture(session, JoinArgs(argv)) : null;
        int revision = session.Revision;
        CinematicScript? script = session.Script;
        PoseKey? selected = before is not null ? SelectedKeyOf(session) : null;
        RunCore(name, a, host, session, print);
        if (before is not null && (session.Revision != revision || !ReferenceEquals(script, session.Script)))
        {
            session.History.Push(before);
            // The selection follows its keyframe through edits that renumber keys (an add before it, a move past
            // it, a shot split) and clears when the key is gone or the script was replaced.
            session.SelectedKey = selected is not null && ReferenceEquals(script, session.Script) ? Locate(session.Script!, selected) : (-1, -1);
        }
        return true;
    }

    private static PoseKey? SelectedKeyOf(CampathSession session)
    {
        (int si, int ki) = session.SelectedKey;
        return session.Script is { } s && si >= 0 && si < s.Shots.Count && ki >= 0 && ki < s.Shots[si].Keys.Count
            ? s.Shots[si].Keys[ki]
            : null;
    }

    private static (int, int) Locate(CinematicScript s, PoseKey key)
    {
        for (int si = 0; si < s.Shots.Count; si++)
        {
            int ki = s.Shots[si].Keys.IndexOf(key);
            if (ki >= 0)
                return (si, ki);
        }
        return (-1, -1);
    }

    private static string JoinArgs(IReadOnlyList<string> argv)
    {
        string line = string.Join(' ', argv);
        return line.Length > 80 ? line[..80] + "…" : line;
    }

    private static void RunCore(string name, Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        switch (name)
        {
            case "campath_new": New(a, host, session, print); break;
            case "campath_load": Load(a, host, session, print); break;
            case "campath_save": Save(a, host, session, print); break;
            case "campath_list": List(host, print); break;
            case "campath_info": Info(a, host, session, print); break;
            case "campath_key": Key(a, host, session, print); break;
            case "campath_shot": Shot(a, host, session, print); break;
            case "campath_play": Play(a, host, session, print); break;
            case "campath_stop":
                if (host.Previewing)
                {
                    host.SetPreview(false);
                    print("campath: preview stopped");
                }
                else
                    print("campath: not previewing");
                break;
            case "campath_record": Record(a, host, session, print); break;
            case "campath_goto": Goto(a, host, session, print); break;
            case "campath_select": Select(a, host, session, print); break;
            case "campath_players": Players(host, print); break;
            case "campath_rename": Rename(a, host, session, print); break;
            case "campath_undo":
                print(session.History.Undo(session) is { } undone ? $"campath: undid '{undone}'" : "campath: nothing to undo");
                break;
            case "campath_redo":
                print(session.History.Redo(session) is { } redone ? $"campath: redid '{redone}'" : "campath: nothing to redo");
                break;
        }
    }

    /// <summary>
    /// [T75] The unsaved-changes guard: replacing a script that has unsaved edits needs the same command twice in a row
    /// (a bind or macro cannot drop an afternoon's keyframes by accident). Returns true when the command may go ahead.
    /// </summary>
    private static bool ConfirmDiscard(Args a, CampathSession session, Action<string> print)
    {
        if (!session.Dirty || session.Script is not { } current)
        {
            session.PendingDiscard = null;
            return true;
        }
        string line = a.Line;
        if (session.PendingDiscard == line)
        {
            session.PendingDiscard = null;
            return true;
        }
        session.PendingDiscard = line;
        print($"campath: '{CinematicScriptIo.Printable(current.Name)}' has unsaved changes — campath_save first, or run "
              + "the same command again to discard them (campath_undo brings them back)");
        return false;
    }

    /// <summary>The most numbered autosaves tried for one script name before giving up.</summary>
    public const int MaxAutosaveSlots = 999;

    /// <summary>
    /// [T75] The second unsaved-changes guard: when a replay ends with unsaved edits, they are written to
    /// <c>&lt;scripts&gt;/autosave/&lt;name&gt;.xgcs</c> rather than lost. Returns the file written, or null.
    /// <para>
    /// Never over an earlier autosave: that file is the only copy of some other session's unsaved work (a session
    /// that quit without saving take1, then one that loaded the saved take1 and nudged a key). A taken name gets the
    /// first free <c>&lt;name&gt;-2</c>, <c>-3</c> … up to <see cref="MaxAutosaveSlots"/>; the user deletes autosaves.
    /// </para>
    /// </summary>
    public static string? AutosaveIfDirty(CampathSession session, string scriptsDirectory)
    {
        if (!session.Dirty || session.Script is not { } script)
            return null;
        string name = script.Name.Length > 0 ? script.Name : "campath";
        var safe = new System.Text.StringBuilder();
        foreach (char c in name)
            safe.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_');
        string dir = Path.Combine(scriptsDirectory, "autosave");
        for (int slot = 1; slot <= MaxAutosaveSlots; slot++)
        {
            string candidate = slot == 1 ? safe.ToString() : string.Create(CultureInfo.InvariantCulture, $"{safe}-{slot}");
            if (!TryResolvePath(dir, candidate, out string path, out _))
                return null;
            if (File.Exists(path))
                continue;
            return CinematicScriptIo.WriteFile(script, path) is null ? path : null;
        }
        return null;
    }

    private static void Select(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (session.Script is not { } s)
        {
            print("campath_select: no script");
            return;
        }
        string what = a.Count > 1 ? a[1].Trim().ToLowerInvariant() : "";
        if (what is "" or "none")
        {
            session.SelectedKey = (-1, -1);
            print("campath: no keyframe selected");
            return;
        }
        if (what is "next" or "prev")
        {
            var all = new List<(int Shot, int Key, double Time)>();
            for (int si = 0; si < s.Shots.Count; si++)
                for (int ki = 0; ki < s.Shots[si].Keys.Count; ki++)
                    all.Add((si, ki, s.Shots[si].Keys[ki].Time));
            if (all.Count == 0)
            {
                print("campath_select: the script has no keyframes");
                return;
            }
            all.Sort(static (x, y) => x.Time != y.Time ? x.Time.CompareTo(y.Time) : x.Shot.CompareTo(y.Shot));
            int current = all.FindIndex(e => (e.Shot, e.Key) == session.SelectedKey);
            int next;
            if (current < 0)
            {
                // From the screen time: the first key after it (next) or before it (prev).
                double now = host.ScreenTime;
                next = what == "next" ? all.FindIndex(e => e.Time > now + 1e-6) : all.FindLastIndex(e => e.Time < now - 1e-6);
                if (next < 0)
                    next = what == "next" ? 0 : all.Count - 1;
            }
            else
                next = (current + (what == "next" ? 1 : all.Count - 1)) % all.Count;
            session.SelectedKey = (all[next].Shot, all[next].Key);
        }
        else if (TryKeyRef(a[1], s, session, host, out int shot, out int key, out string? error))
            session.SelectedKey = (shot, key);
        else
        {
            print($"campath_select: {error}");
            return;
        }
        (int fs, int fk) = session.SelectedKey;
        print($"campath: selected key {fs}.{fk} {KeyLine(host, s.Shots[fs].Keys[fk])}");
    }

    // =====================================================================================
    //  Files
    // =====================================================================================

    private static void New(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (!ConfirmDiscard(a, session, print))
            return;
        string name = a.Count > 1 ? a[1] : "";
        session.Script = NewScript(host, name);
        session.Path = null;
        session.Dirty = true;
        session.SelectedShot = -1;
        print($"campath: new script '{session.Script.Name}' for {Describe(host.PlayingDemo)}");
    }

    private static CinematicScript NewScript(ICampathHost host, string name)
    {
        CinematicDemoBinding demo = host.PlayingDemo.Clone();
        if (name.Length == 0)
            name = demo.File.Length > 0 ? System.IO.Path.GetFileNameWithoutExtension(demo.File) : "campath";
        return new CinematicScript { Name = name.Length > CinematicScriptIo.MaxStringLength ? name[..CinematicScriptIo.MaxStringLength] : name, Demo = demo };
    }

    private static CinematicScript EnsureScript(ICampathHost host, CampathSession session, Action<string> print)
    {
        if (session.Script is { } s)
            return s;
        session.Script = NewScript(host, "");
        session.Dirty = true;
        print($"campath: new script '{session.Script.Name}'");
        return session.Script;
    }

    /// <summary>
    /// Where <paramref name="name"/> lives: a bare or relative name under <paramref name="directory"/> (no <c>..</c>
    /// segments), an absolute path as given; <c>.xgcs</c> is appended when missing, so a save can never overwrite a
    /// file of another kind (a crafted alias cannot aim <c>campath_save</c> at a config or a program).
    /// </summary>
    public static bool TryResolvePath(string directory, string name, out string path, out string? error)
    {
        path = "";
        error = null;
        name = name.Trim().Trim('"');
        if (name.Length == 0)
        {
            error = "no script name";
            return false;
        }
        if (name.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0)
        {
            error = $"'{CinematicScriptIo.Printable(name)}' is not a valid file name";
            return false;
        }
        if (!name.EndsWith(CinematicScriptIo.Extension, StringComparison.OrdinalIgnoreCase))
            name += CinematicScriptIo.Extension;
        if (System.IO.Path.IsPathRooted(name))
        {
            path = System.IO.Path.GetFullPath(name);
            return true;
        }
        foreach (string part in name.Replace('\\', '/').Split('/'))
            if (part == "..")
            {
                error = "a script name may not contain '..' (give an absolute path to save elsewhere)";
                return false;
            }
        path = System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, name));
        return true;
    }

    private static void Load(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (a.Count < 2)
        {
            print("usage: campath_load <name|path>");
            return;
        }
        if (!TryResolvePath(host.ScriptsDirectory, a[1], out string path, out string? error))
        {
            print($"campath_load: {error}");
            return;
        }
        CinematicLoadResult r = CinematicScriptIo.ReadFile(path, host.Sources);
        if (!r.Ok)
        {
            print($"campath_load: cannot load {path}:");
            for (int i = 0; i < r.Errors.Count && i < 10; i++)
                print($"  {r.Errors[i]}");
            if (r.Errors.Count > 10)
                print($"  …and {r.Errors.Count - 10} more");
            return;
        }
        if (!ConfirmDiscard(a, session, print))
            return;
        session.Script = r.Script;
        session.Path = path;
        session.Dirty = false;
        session.SelectedShot = -1;
        session.Touch();
        CinematicScript s = r.Script!;
        print($"campath: loaded '{CinematicScriptIo.Printable(s.Name)}' ({s.Shots.Count} shot(s), {Span(s)}) from {path}");
        foreach (string w in r.Warnings)
            print($"  warning: {w}");
        foreach (string w in CinematicScriptIo.CheckBinding(s, host.PlayingDemo))
            print($"  warning: {w}");
    }

    private static void Save(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (session.Script is not { } script)
        {
            print("campath_save: no script (campath_new or campath_load first)");
            return;
        }
        string? path = session.Path;
        if (a.Count > 1 || path is null)
        {
            string name = a.Count > 1 ? a[1] : script.Name;
            if (!TryResolvePath(host.ScriptsDirectory, name, out string resolved, out string? error))
            {
                print($"campath_save: {error}");
                return;
            }
            path = resolved;
        }
        // A script saved over this demo is now this demo's script, but only after a successful write.
        CinematicDemoBinding original = script.Demo;
        CinematicDemoBinding playing = host.PlayingDemo;
        if (playing.File.Length > 0)
            script.Demo = playing.Clone();
        if (CinematicScriptIo.WriteFile(script, path, host.Sources, out var warnings) is { } failure)
        {
            script.Demo = original;
            print($"campath_save: could not write {path}: {failure}");
            return;
        }
        session.Path = path;
        session.Dirty = false;
        session.Touch();
        session.History.MarkAllDirty(); // every other state in the history now differs from the file
        print($"campath: saved {path} ({script.Shots.Count} shot(s), {Span(script)})");
        foreach (string w in warnings)
            print($"  warning: {w}");
    }

    // =====================================================================================
    //  [T75] Players and file management (the editor's picker and Save As / Load dialogs use these too)
    // =====================================================================================

    private static void Players(ICampathHost host, Action<string> print)
    {
        IReadOnlyList<CampathPlayer> players = host.ListPlayers();
        if (players.Count == 0)
        {
            print("campath_players: no players known for this demo");
            return;
        }
        int followed = host.FollowedSubject;
        foreach (CampathPickerRow row in CampathPicker.Rows(players, followed))
            print($"  {(row.Present ? "*" : " ")}{(row.Current ? ">" : " ")} {row.Label}");
        if (players.Count > CampathPicker.MaxRows)
            print($"  …and {players.Count - CampathPicker.MaxRows} more (name them by id)");
        print($"{players.Count} player(s); * = in view at the playhead{(followed > 0 ? ", > = followed" : "")}");
    }

    /// <summary>
    /// [T75] <c>campath_rename &lt;name&gt; &lt;newname&gt;</c>: a script file under the scripts folder gets a new name (the
    /// script's own <c>name</c> inside follows). Never over an existing file — the Save As dialog asks before an
    /// overwrite; a rename has no such step, so it refuses. The session follows a rename of the file it has loaded.
    /// </summary>
    private static void Rename(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (a.Count < 3)
        {
            print("usage: campath_rename <name> <newname>");
            return;
        }
        if (!TryResolvePath(host.ScriptsDirectory, a[1], out string from, out string? error)
            || !TryResolvePath(host.ScriptsDirectory, a[2], out string to, out error))
        {
            print($"campath_rename: {error}");
            return;
        }
        if (!File.Exists(from))
        {
            print($"campath_rename: no script {from}");
            return;
        }
        if (string.Equals(from, to, StringComparison.Ordinal))
        {
            print("campath_rename: that is its name already");
            return;
        }
        bool caseOnly = string.Equals(from, to, StringComparison.OrdinalIgnoreCase);
        // A case-only rename: on a case-insensitive file system File.Exists(to) is the source itself, but on a
        // case-sensitive one it may be a different script — only a file stored under exactly that name counts.
        if (caseOnly ? FileExistsExactCase(to) : File.Exists(to))
        {
            print($"campath_rename: {to} exists; pick another name (or delete that file first)");
            return;
        }
        string newName = System.IO.Path.GetFileNameWithoutExtension(to);
        CinematicLoadResult r = CinematicScriptIo.ReadFile(from, host.Sources);
        try
        {
            if (r.Ok)
            {
                // Rewrite under the new name (atomic), then drop the old file: the name inside matches the file.
                r.Script!.Name = newName.Length > CinematicScriptIo.MaxStringLength ? newName[..CinematicScriptIo.MaxStringLength] : newName;
                if (caseOnly)
                {
                    // A case-only rename on a case-insensitive file system: through a temporary name.
                    string temp = from + ".renaming";
                    File.Move(from, temp);
                    from = temp;
                }
                if (CinematicScriptIo.WriteFile(r.Script, to, host.Sources, out _) is { } failure)
                {
                    RestoreTemp(from, caseOnly);
                    print($"campath_rename: could not write {to}: {failure}");
                    return;
                }
                File.Delete(from);
            }
            else
                File.Move(from, to); // unreadable: moved as it is (its errors are campath_load's to report)
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RestoreTemp(from, caseOnly);
            print($"campath_rename: {ex.Message}");
            return;
        }
        string resolvedFrom = caseOnly ? from[..^".renaming".Length] : from;
        if (session.Path is { } loaded && string.Equals(System.IO.Path.GetFullPath(loaded), resolvedFrom, StringComparison.Ordinal))
        {
            session.Path = to;
            if (session.Script is { } open)
                open.Name = newName;
            session.Touch();
        }
        print($"campath: renamed to {to}");
    }

    /// <summary>A failed case-only rename puts the script back under its own name (never leaves a <c>.renaming</c>).</summary>
    private static void RestoreTemp(string from, bool caseOnly)
    {
        if (!caseOnly || !from.EndsWith(".renaming", StringComparison.Ordinal) || !File.Exists(from))
            return;
        try
        {
            File.Move(from, from[..^".renaming".Length]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left as <name>.xgcs.renaming; the error above is what the user sees.
        }
    }

    /// <summary>
    /// [T75] Whether a file is stored under exactly <paramref name="path"/>'s name, letter case included. On a
    /// case-insensitive file system <see cref="File.Exists(string)"/> also answers for <c>Take.xgcs</c> when only
    /// <c>take.xgcs</c> is there; a case-only rename must not mistake its own source for a different file, and on a
    /// case-sensitive file system must not miss a different file that differs only in case.
    /// </summary>
    public static bool FileExistsExactCase(string path)
    {
        if (!File.Exists(path))
            return false;
        string? dir = System.IO.Path.GetDirectoryName(path);
        string file = System.IO.Path.GetFileName(path);
        if (string.IsNullOrEmpty(dir))
            return true;
        try
        {
            var options = new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, RecurseSubdirectories = false };
            foreach (string f in Directory.EnumerateFiles(dir, file, options))
                if (string.Equals(System.IO.Path.GetFileName(f), file, StringComparison.Ordinal))
                    return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // cannot tell: assume taken (a rename refuses rather than overwrites)
        }
    }

    private static void List(ICampathHost host, Action<string> print)
    {
        string dir = host.ScriptsDirectory;
        string[] files;
        try
        {
            files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*" + CinematicScriptIo.Extension) : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            print($"campath_list: {ex.Message}");
            return;
        }
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        if (files.Length == 0)
        {
            print($"campath_list: no scripts in {dir}");
            return;
        }
        int shown = 0;
        foreach (string f in files)
        {
            if (shown++ >= 200)
            {
                print($"  …and {files.Length - 200} more");
                break;
            }
            CinematicLoadResult r = CinematicScriptIo.ReadFile(f, host.Sources);
            string name = System.IO.Path.GetFileNameWithoutExtension(f);
            if (!r.Ok)
            {
                print($"  {name}  (unreadable: {(r.Errors.Count > 0 ? r.Errors[0] : "?")})");
                continue;
            }
            CinematicScript s = r.Script!;
            bool mine = string.Equals(s.Demo.File, host.PlayingDemo.File, StringComparison.OrdinalIgnoreCase);
            print($"  {name}  {(mine ? "*" : " ")} demo {CinematicScriptIo.Printable(s.Demo.File)}, {s.Shots.Count} shot(s), {Span(s)}");
        }
        print($"{files.Length} script(s) in {dir} (* = made for the playing demo)");
    }

    // =====================================================================================
    //  Info
    // =====================================================================================

    private static void Info(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (session.Script is not { } s)
        {
            print("campath: no script (campath_new, campath_load)");
            return;
        }
        if (a.Count > 1)
        {
            if (!a.TryInt(1, out int n) || n < 0 || n >= s.Shots.Count)
            {
                print($"campath_info: no shot '{a[1]}' (0..{s.Shots.Count - 1})");
                return;
            }
            CinematicShot shot = s.Shots[n];
            print($"shot {n}: {ShotLine(host, shot)}");
            for (int k = 0; k < shot.Keys.Count; k++)
                print($"  {n}.{k}  {KeyLine(host, shot.Keys[k])}");
            return;
        }
        print($"campath '{CinematicScriptIo.Printable(s.Name)}'{(session.Dirty ? " (unsaved)" : "")} — {Describe(s.Demo)}; {session.Path ?? "not saved yet"}");
        int active = ActiveShot(s, session, host);
        for (int i = 0; i < s.Shots.Count; i++)
            print($"  {(i == active ? ">" : " ")}{i}  {ShotLine(host, s.Shots[i])}");
        if (s.Shots.Count == 0)
            print("  (no shots yet: campath_key add, campath_shot add, or campath_record)");
        string state = host.Previewing ? "previewing" : "editing";
        if (session.Recording)
            state += $", recording at {session.RecordHz:0.#} Hz ({session.RecordedSamples.Count} samples{(session.RecorderFull ? ", FULL" : "")})";
        print($"  {state}; screen at {ReplayCommandParsing.FormatTime(host.ScreenTime)}{(session.SelectedShot >= 0 ? $"; shot {session.SelectedShot} selected" : "")}");
    }

    private static string ShotLine(ICampathHost host, CinematicShot s)
    {
        string range = $"{ReplayCommandParsing.FormatTime(s.Start)}-{ReplayCommandParsing.FormatTime(s.End)}";
        string tr = s.Transition == ShotTransition.Blend ? $"blend {s.BlendSeconds:0.##}s" : "cut";
        string what = s.Source switch
        {
            ShotSourceNames.Cinematic => $"cinematic, {s.Keys.Count} key(s)",
            ShotSourceNames.Static => "static",
            ShotSourceNames.Follow => $"follow {host.DescribeSubject(s.SubjectId)} {(s.View == FollowView.FirstPerson ? "firstperson" : "chase")}",
            ShotSourceNames.Director => $"director {(s.Director.Length > 0 ? s.Director : ShotSourceNames.DefaultDirector)}{(s.SubjectId > 0 ? " on " + host.DescribeSubject(s.SubjectId) : "")}",
            _ => CinematicScriptIo.Printable(s.Source),
        };
        return $"{range}  {tr,-10} {what}{(s.Fov > 0 ? $" fov {s.Fov:0.#}" : "")}";
    }

    private static string KeyLine(ICampathHost host, PoseKey k)
        => string.Create(CultureInfo.InvariantCulture,
            $"{ReplayCommandParsing.FormatTime(k.Time)} ({k.Time:0.###}s)  pos {k.Position.X:0.#} {k.Position.Y:0.#} {k.Position.Z:0.#}  ang {k.Angles.X:0.#} {k.Angles.Y:0.#} {k.Angles.Z:0.#}")
           + (k.Fov > 0 ? $"  fov {k.Fov:0.#}" : "")
           + (k.Ease != KeyEase.Linear ? $"  ease {CinematicScriptIo.EaseName(k.Ease)}" : "")
           + (k.LookAtId != 0 ? $"  lookat {host.DescribeSubject(k.LookAtId)}" : "");

    private static string Describe(CinematicDemoBinding d)
        => d.File.Length == 0 ? "no demo" : $"demo {CinematicScriptIo.Printable(d.File)} ({ReplayCommandParsing.FormatTime(d.DurationSeconds)})";

    private static string Span(CinematicScript s)
        => s.Shots.Count == 0 ? "empty" : $"{ReplayCommandParsing.FormatTime(s.StartTime)}-{ReplayCommandParsing.FormatTime(s.EndTime)}";

    // =====================================================================================
    //  Keys
    // =====================================================================================

    /// <summary>The shot edits act on: the pinned one, else the one under the screen time (−1 = none).</summary>
    private static int ActiveShot(CinematicScript s, CampathSession session, ICampathHost host)
    {
        if (session.SelectedShot >= 0 && session.SelectedShot < s.Shots.Count)
            return session.SelectedShot;
        int i = s.ShotIndexAt(host.ScreenTime);
        return i >= 0 && s.Shots[i].Contains(host.ScreenTime) ? i : -1;
    }

    /// <summary>A key reference: <c>n</c> in the active shot, or <c>shot.n</c>.</summary>
    private static bool TryKeyRef(string text, CinematicScript s, CampathSession session, ICampathHost host,
        out int shot, out int key, out string? error)
    {
        shot = key = -1;
        error = null;
        string t = text.Trim();
        if (t.Equals("sel", StringComparison.OrdinalIgnoreCase))
        {
            (shot, key) = session.SelectedKey;
            if (shot < 0 || shot >= s.Shots.Count || key < 0 || key >= s.Shots[shot].Keys.Count)
            {
                error = "no keyframe selected (campath_select)";
                return false;
            }
            return true;
        }
        int dot = t.IndexOf('.');
        if (dot >= 0)
        {
            if (!int.TryParse(t[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out shot)
                || !int.TryParse(t[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out key))
            {
                error = $"bad keyframe '{t}' (n, or shot.n)";
                return false;
            }
        }
        else
        {
            if (!int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out key))
            {
                error = $"bad keyframe '{t}' (n, or shot.n)";
                return false;
            }
            shot = ActiveShot(s, session, host);
            if (shot < 0)
            {
                error = "no shot at the playhead: name the key as shot.n (campath_info lists them)";
                return false;
            }
        }
        if (shot < 0 || shot >= s.Shots.Count)
        {
            error = $"no shot {shot}";
            return false;
        }
        if (key < 0 || key >= s.Shots[shot].Keys.Count)
        {
            error = $"shot {shot} has no keyframe {key} ({s.Shots[shot].Keys.Count} key(s))";
            return false;
        }
        return true;
    }

    private static void Key(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        string verb = a.Count > 1 ? a[1].ToLowerInvariant() : "";
        switch (verb)
        {
            case "add": KeyAdd(a, host, session, print); return;
            case "insert": KeyInsert(a, host, session, print); return;
            case "delete": case "del": case "remove": KeyDelete(a, host, session, print); return;
            case "move": KeyMove(a, host, session, print); return;
            case "set": KeySet(a, host, session, print); return;
            default:
                print("usage: campath_key add|insert|delete|move|set … (campath_key add alone keys the camera now)");
                return;
        }
    }

    private static void KeyAdd(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        PoseKey key;
        if (a.Count > 2)
        {
            // Explicit: t x y z pitch yaw [roll] [fov].
            float roll = 0f, fov = 0f;
            if (a.Count < 8 || !TryTime(a[2], host.ScreenTime, host, out double t)
                || !a.TryFloats(3, 5, out float[] v)
                || (a.Count > 8 && !a.TryFloat(8, out roll)) || (a.Count > 9 && !a.TryFloat(9, out fov)))
            {
                print("usage: campath_key add [t x y z pitch yaw [roll] [fov]]");
                return;
            }
            if (!ValidFov(fov))
            {
                print("campath_key: fov is 0 (the viewer's own) or 1-179");
                return;
            }
            key = new PoseKey { Time = t, Position = new Vector3(v[0], v[1], v[2]), Angles = new Vector3(v[3], v[4], roll), Fov = fov };
        }
        else
        {
            if (host.CameraPose is not { } pose)
            {
                print("campath_key: no camera yet");
                return;
            }
            key = new PoseKey { Time = host.ScreenTime, Position = pose.Origin, Angles = pose.Angles, Fov = pose.HasFov ? pose.Fov : 0f };
        }
        if (!ValidAngles(key.Angles, print))
            return;
        if (!(key.Time >= 0) || key.Time > CinematicScriptIo.MaxTime)
        {
            print("campath_key: time out of range");
            return;
        }

        CinematicScript s = EnsureScript(host, session, print);
        if (!TryCinematicShotFor(s, key.Time, out int shotIndex, out string? error))
        {
            print($"campath_key: {error}");
            return;
        }
        CinematicShot shot = s.Shots[shotIndex];
        int at = shot.Keys.FindIndex(k => Math.Abs(k.Time - key.Time) < 1e-4);
        if (at >= 0)
            shot.Keys[at] = key;
        else
        {
            shot.Keys.Add(key);
            shot.SortKeys();
            at = shot.Keys.IndexOf(key);
        }
        session.Dirty = true;
        print($"campath: key {shotIndex}.{at} {KeyLine(host, key)}");
    }

    /// <summary>
    /// The cinematic shot a key at <paramref name="t"/> belongs in, creating or stretching one so that a path made of
    /// keys spans exactly its first to its last key: a shot that covers t must be a cinematic one; in a gap, the
    /// cinematic shot just after grows back to t, else the cinematic shot just before grows on to t; otherwise a new,
    /// minimal cinematic shot starts at t. Gaps between shots hold the previous shot's end (EvaluateAt's fallback),
    /// so nothing is stretched to fill one; that keeps a script's span (what <c>--capture-script</c> renders) the
    /// span of what was keyed, not "to the end of the demo".
    /// </summary>
    private static bool TryCinematicShotFor(CinematicScript s, double t, out int index, out string? error)
    {
        error = null;
        int i = s.ShotIndexAt(t);
        if (i >= 0 && s.Shots[i].Contains(t))
        {
            index = i;
            if (s.Shots[i].Source == ShotSourceNames.Cinematic)
                return true;
            error = $"the shot at {ReplayCommandParsing.FormatTime(t)} is a {s.Shots[i].Source} shot (campath_shot add cinematic there first)";
            return false;
        }
        int next = i + 1 < s.Shots.Count ? i + 1 : -1;
        if (i < 0 && s.Shots.Count > 0)
            next = 0;
        if (next >= 0 && s.Shots[next].Source == ShotSourceNames.Cinematic)
        {
            s.Shots[next].Start = t;
            index = next;
            return true;
        }
        double ceiling = next >= 0 ? s.Shots[next].Start : double.PositiveInfinity;
        if (i >= 0 && s.Shots[i].Source == ShotSourceNames.Cinematic)
        {
            s.Shots[i].End = Math.Min(Math.Max(t, s.Shots[i].Start) + MinShotSeconds, ceiling);
            index = i;
            return true;
        }
        index = s.InsertShot(new CinematicShot { Start = t, End = Math.Min(t + MinShotSeconds, ceiling), Source = ShotSourceNames.Cinematic });
        return true;
    }

    /// <summary>How far a keyed shot runs past its last key: a shot's end is exclusive, and the last key must be in
    /// it to be reached exactly (a millisecond, far below a frame).</summary>
    private const double MinShotSeconds = 0.001;

    private static void KeyInsert(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (!TryKeyArg(a, 2, 3, "usage: campath_key insert <key>", host, session, print, out CinematicScript s, out int si, out int ki))
            return;
        CinematicShot shot = s.Shots[si];
        if (ki + 1 >= shot.Keys.Count)
        {
            print($"campath_key: {si}.{ki} is the last key; insert goes between a key and the next (use campath_key add)");
            return;
        }
        PoseKey k0 = shot.Keys[ki], k1 = shot.Keys[ki + 1];
        double t = (k0.Time + k1.Time) * 0.5;
        var ctx = new ShotContext(t, EmptyEntitySampler.Instance, CinematicEnvironment.Default, s, si);
        // The path's own pose there (stored angles: a look-at key's aim depends on where the subject is).
        ViewPose p = CinematicPathSource.EvaluatePath(shot.Keys, t, ctx) ?? k0.ToPose();
        var key = new PoseKey { Time = t, Position = p.Origin, Angles = p.Angles, Fov = p.Fov, Ease = k0.Ease };
        shot.Keys.Insert(ki + 1, key);
        session.Dirty = true;
        print($"campath: key {si}.{ki + 1} {KeyLine(host, key)}");
    }

    /// <summary>The script and the key named by argument <paramref name="index"/> (printing why not).</summary>
    private static bool TryKeyArg(Args a, int index, int minArgs, string usage, ICampathHost host, CampathSession session,
        Action<string> print, out CinematicScript s, out int si, out int ki)
    {
        s = null!;
        si = ki = -1;
        if (session.Script is not { } script)
        {
            print("campath_key: no script (campath_new, campath_load)");
            return false;
        }
        s = script;
        if (a.Count < minArgs)
        {
            print(usage);
            return false;
        }
        if (!TryKeyRef(a[index], script, session, host, out si, out ki, out string? error))
        {
            print($"campath_key: {error}");
            return false;
        }
        return true;
    }

    private static void KeyDelete(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (!TryKeyArg(a, 2, 3, "usage: campath_key delete <key>", host, session, print, out CinematicScript s, out int si, out int ki))
            return;
        CinematicShot shot = s.Shots[si];
        shot.Keys.RemoveAt(ki);
        session.Dirty = true;
        if (shot.Keys.Count == 0 && shot.Source is ShotSourceNames.Cinematic or ShotSourceNames.Static)
        {
            s.Shots.RemoveAt(si);
            if (session.SelectedShot >= s.Shots.Count)
                session.SelectedShot = -1;
            print($"campath: deleted key {si}.{ki}, the shot's last; shot {si} removed");
            return;
        }
        print($"campath: deleted key {si}.{ki}");
    }

    private static void KeyMove(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (!TryKeyArg(a, 2, 4, "usage: campath_key move <key> <time|+rel|-rel> [fit]", host, session, print, out CinematicScript s, out int si, out int ki))
            return;
        CinematicShot shot = s.Shots[si];
        PoseKey key = shot.Keys[ki];
        if (!TryTime(a[3], key.Time, host, out double t) || t < 0)
        {
            print($"campath_key: bad time '{a[3]}'");
            return;
        }
        // [T75] "fit" (the editor's timeline drag): keep the key between the neighbouring shots and re-span a cinematic
        // shot from its first to its last key, so dragging an end key retimes the shot instead of falling outside it.
        bool fit = a.Count > 4 && a[4].Equals("fit", StringComparison.OrdinalIgnoreCase);
        (bool wrapStart, bool wrapEnd) = CinematicEditing.WrapsKeys(shot);
        if (fit)
            t = CinematicEditing.ClampKeyTime(s, si, ki, t);
        if (shot.Keys.Exists(k => !ReferenceEquals(k, key) && Math.Abs(k.Time - t) < 1e-4))
        {
            print($"campath_key: shot {si} already has a key at {ReplayCommandParsing.FormatTime(t)}");
            return;
        }
        key.Time = t;
        shot.SortKeys();
        session.Dirty = true;
        int now = shot.Keys.IndexOf(key);
        if (fit)
            CinematicEditing.FitShotToKeys(s, si, wrapStart, wrapEnd);
        string outside = shot.Contains(t) ? "" : $" (outside the shot's {ReplayCommandParsing.FormatTime(shot.Start)}-{ReplayCommandParsing.FormatTime(shot.End)}: it shapes the curve but is never reached; campath_shot range)";
        print($"campath: key {si}.{ki} -> {si}.{now} at {ReplayCommandParsing.FormatTime(t)}{outside}");
    }

    private static void KeySet(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (!TryKeyArg(a, 2, 3, "usage: campath_key set <key> [here|pos x y z|ang p y [r]|fov f|ease e|lookat who|none|time t]…", host, session, print, out CinematicScript s, out int si, out int ki))
            return;
        CinematicShot shot = s.Shots[si];
        PoseKey edited = shot.Keys[ki].Clone();
        int i = 3;
        if (a.Count == 3)
        {
            // No fields: the camera's pose now, keeping the key's time.
            if (!SetHere(edited, host, print))
                return;
        }
        while (i < a.Count)
        {
            string field = a[i++].ToLowerInvariant();
            switch (field)
            {
                case "here":
                    if (!SetHere(edited, host, print)) return;
                    break;
                case "pos":
                    if (!a.TryFloats(i, 3, out float[] p)) { print("campath_key: pos x y z"); return; }
                    edited.Position = new Vector3(p[0], p[1], p[2]);
                    i += 3;
                    break;
                case "ang":
                {
                    if (!a.TryFloats(i, 2, out float[] g)) { print("campath_key: ang pitch yaw [roll]"); return; }
                    i += 2;
                    float roll = edited.Angles.Z;
                    if (i < a.Count && a.TryFloat(i, out float r)) { roll = r; i++; }
                    edited.Angles = new Vector3(g[0], g[1], roll);
                    break;
                }
                case "fov":
                    if (!a.TryFloat(i, out float fov) || !ValidFov(fov)) { print("campath_key: fov 0 (the viewer's own) or 1-179"); return; }
                    edited.Fov = fov;
                    i++;
                    break;
                case "ease":
                    if (i >= a.Count || !CinematicScriptIo.TryParseEase(a[i], out KeyEase e)) { print("campath_key: ease linear|in|out|inout"); return; }
                    edited.Ease = e;
                    i++;
                    break;
                case "lookat":
                {
                    if (i >= a.Count) { print("campath_key: lookat <who|none>"); return; }
                    string who = a[i++];
                    if (who.Equals("none", StringComparison.OrdinalIgnoreCase) || who == "0")
                        edited.LookAtId = 0;
                    else if (host.TryResolveSubject(who, out int id, out string? err))
                        edited.LookAtId = id;
                    else { print($"campath_key: {err}"); return; }
                    break;
                }
                case "time":
                    if (i >= a.Count || !TryTime(a[i], edited.Time, host, out double t) || t < 0) { print("campath_key: time <t|+rel|-rel>"); return; }
                    edited.Time = t;
                    i++;
                    break;
                default:
                    print($"campath_key: unknown field '{CinematicScriptIo.Printable(field)}' (here, pos, ang, fov, ease, lookat, time)");
                    return;
            }
        }
        if (!ValidAngles(edited.Angles, print))
            return;
        if (shot.Keys.Exists(k => !ReferenceEquals(k, shot.Keys[ki]) && Math.Abs(k.Time - edited.Time) < 1e-4))
        {
            print($"campath_key: shot {si} already has a key at {ReplayCommandParsing.FormatTime(edited.Time)}");
            return;
        }
        // [T75] Into the key object itself, not a replacement: the selection (and a drag in progress) hold the key by
        // reference, and `campath_key set sel …` (the editor's Set here and look-at) must leave it selected.
        PoseKey key = shot.Keys[ki];
        key.Time = edited.Time;
        key.Position = edited.Position;
        key.Angles = edited.Angles;
        key.Fov = edited.Fov;
        key.Ease = edited.Ease;
        key.LookAtId = edited.LookAtId;
        shot.SortKeys();
        session.Dirty = true;
        print($"campath: key {si}.{shot.Keys.IndexOf(key)} {KeyLine(host, key)}");
    }

    private static bool SetHere(PoseKey k, ICampathHost host, Action<string> print)
    {
        if (host.CameraPose is not { } pose)
        {
            print("campath_key: no camera yet");
            return false;
        }
        k.Position = pose.Origin;
        k.Angles = pose.Angles;
        if (pose.HasFov)
            k.Fov = pose.Fov;
        return true;
    }

    private static bool ValidAngles(Vector3 angles, Action<string> print)
    {
        const float limit = CinematicScriptIo.MaxAngle;
        if (Math.Abs(angles.X) <= limit && Math.Abs(angles.Y) <= limit && Math.Abs(angles.Z) <= limit)
            return true;
        print($"campath: pitch, yaw and roll must be within ±{limit}");
        return false;
    }

    private static bool ValidFov(float fov) => fov == 0f || (fov >= 1f && fov <= 179f);

    // =====================================================================================
    //  Shots
    // =====================================================================================

    private static void Shot(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        string verb = a.Count > 1 ? a[1].ToLowerInvariant() : "";
        if (verb == "add")
        {
            ShotAdd(a, host, session, print);
            return;
        }
        if (session.Script is not { } s)
        {
            print("campath_shot: no script (campath_new, campath_load)");
            return;
        }
        switch (verb)
        {
            case "delete": case "del": case "remove":
            {
                if (!ShotArg(a, 2, s, session, host, required: true, out int n, print)) return;
                s.Shots.RemoveAt(n);
                session.SelectedShot = -1;
                session.Dirty = true;
                print($"campath: shot {n} deleted");
                return;
            }
            case "cut":
            {
                if (!ShotArg(a, 2, s, session, host, required: false, out int n, print)) return;
                s.Shots[n].Transition = ShotTransition.Cut;
                s.Shots[n].BlendSeconds = 0;
                session.Dirty = true;
                print($"campath: shot {n} cuts in");
                return;
            }
            case "toggle":
            {
                // [T75] The shot list's cut/blend switch as one bindable command: a cut becomes a blend over the
                // shot's previous blend time (else 0.5 s), a blend becomes a cut.
                if (!ShotArg(a, 2, s, session, host, required: false, out int n, print)) return;
                CinematicShot shot = s.Shots[n];
                if (shot.Transition == ShotTransition.Blend)
                {
                    shot.Transition = ShotTransition.Cut;
                    print($"campath: shot {n} cuts in");
                }
                else
                {
                    shot.Transition = ShotTransition.Blend;
                    if (!(shot.BlendSeconds > 0))
                        shot.BlendSeconds = 0.5;
                    print($"campath: shot {n} blends in over {shot.BlendSeconds:0.##}s");
                }
                session.Dirty = true;
                return;
            }
            case "blend":
            {
                if (a.Count < 3 || !a.TryFloat(2, out float sec) || !(sec > 0) || sec > CinematicScriptIo.MaxBlendSeconds)
                {
                    print($"usage: campath_shot blend <seconds 0-{CinematicScriptIo.MaxBlendSeconds}> [shot]");
                    return;
                }
                if (!ShotArg(a, 3, s, session, host, required: false, out int n, print)) return;
                s.Shots[n].Transition = ShotTransition.Blend;
                s.Shots[n].BlendSeconds = sec;
                session.Dirty = true;
                print(n == 0 ? $"campath: shot 0 blends in over {sec:0.##}s (the first shot has nothing to blend from)" : $"campath: shot {n} blends in over {sec:0.##}s");
                return;
            }
            case "range":
            {
                if (a.Count < 5 || !ShotArg(a, 2, s, session, host, required: true, out int n, print))
                {
                    if (a.Count < 5) print("usage: campath_shot range <shot> <from> <to>");
                    return;
                }
                CinematicShot shot = s.Shots[n];
                if (!TryTime(a[3], shot.Start, host, out double from) || !TryTime(a[4], shot.End, host, out double to) || !(to > from) || from < 0)
                {
                    print("campath_shot: range needs from < to");
                    return;
                }
                if ((n > 0 && from < s.Shots[n - 1].End) || (n + 1 < s.Shots.Count && to > s.Shots[n + 1].Start))
                {
                    print("campath_shot: that range overlaps a neighbouring shot (shots may not overlap)");
                    return;
                }
                shot.Start = from;
                shot.End = to;
                session.Dirty = true;
                print($"campath: shot {n} {ShotLine(host, shot)}");
                return;
            }
            case "set":
                ShotSet(a, host, session, s, print);
                return;
            case "select":
            {
                if (a.Count > 2 && a[2].Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    session.SelectedShot = -1;
                    print("campath: key edits act on the shot at the playhead");
                    return;
                }
                if (!ShotArg(a, 2, s, session, host, required: true, out int n, print)) return;
                session.SelectedShot = n;
                print($"campath: shot {n} selected");
                return;
            }
            default:
                print("usage: campath_shot add|delete|cut|blend|range|set|select …");
                return;
        }
    }

    private static bool ShotArg(Args a, int index, CinematicScript s, CampathSession session, ICampathHost host,
        bool required, out int shot, Action<string> print)
    {
        if (index < a.Count)
        {
            if (a.TryInt(index, out shot) && shot >= 0 && shot < s.Shots.Count)
                return true;
            print($"campath_shot: no shot '{a[index]}' ({(s.Shots.Count == 0 ? "none yet" : $"0..{s.Shots.Count - 1}")})");
            return false;
        }
        shot = required ? -1 : ActiveShot(s, session, host);
        if (shot >= 0)
            return true;
        print(required ? "campath_shot: which shot? (campath_info lists them)" : "campath_shot: no shot at the playhead; name one");
        return false;
    }

    private static void ShotAdd(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (a.Count < 3)
        {
            print("usage: campath_shot add <cinematic|static|follow <who> [chase|firstperson]|action <who>|director [name] [who]> [from t] [to t]");
            return;
        }
        string source = a[2].ToLowerInvariant();
        var shot = new CinematicShot { Source = source };
        int i = 3;
        switch (source)
        {
            case ShotSourceNames.Cinematic:
            case ShotSourceNames.Static:
                break;
            case ShotSourceNames.Action:
            {
                // [T79] The action camera on one player: campath_shot add action <who> [from t] [to t].
                if (i >= a.Count || IsTimeKeyword(a[i]))
                {
                    print("campath_shot: action <who>");
                    return;
                }
                if (!host.TryResolveSubject(a[i++], out int id, out string? error))
                {
                    print($"campath_shot: {error}");
                    return;
                }
                shot.SubjectId = id;
                break;
            }
            case ShotSourceNames.Follow:
            {
                if (i >= a.Count || IsTimeKeyword(a[i]))
                {
                    print("campath_shot: follow <who> [chase|firstperson]");
                    return;
                }
                if (!host.TryResolveSubject(a[i++], out int id, out string? error))
                {
                    print($"campath_shot: {error}");
                    return;
                }
                shot.SubjectId = id;
                if (i < a.Count && a[i].Equals("firstperson", StringComparison.OrdinalIgnoreCase)) { shot.View = FollowView.FirstPerson; i++; }
                else if (i < a.Count && a[i].Equals("chase", StringComparison.OrdinalIgnoreCase)) { shot.View = FollowView.Chase; i++; }
                break;
            }
            case ShotSourceNames.Director:
            {
                if (i < a.Count && !IsTimeKeyword(a[i]))
                {
                    string name = a[i++].ToLowerInvariant();
                    if (!ShotSourceRegistry.IsValidName(name))
                    {
                        print($"campath_shot: bad director name '{CinematicScriptIo.Printable(name)}'");
                        return;
                    }
                    shot.Director = name;
                }
                if (i < a.Count && !IsTimeKeyword(a[i]))
                {
                    if (!host.TryResolveSubject(a[i++], out int id, out string? error))
                    {
                        print($"campath_shot: {error}");
                        return;
                    }
                    shot.SubjectId = id;
                }
                else if (host.Sources.TryGet(DirectorShotSource.EffectiveDirector(shot), out IShotSource ds) && ds is IDirectorShotSource
                         && ds.Validate(shot) is not null)
                {
                    // [T75] The action camera (the default director) watches somebody: no player named = the one the
                    // camera follows now; with nobody followed, refuse rather than add a shot that shows nothing.
                    int followed = host.FollowedSubject;
                    if (followed <= 0)
                    {
                        print($"campath_shot: the '{DirectorShotSource.EffectiveDirector(shot)}' director needs a player: "
                              + $"campath_shot add director {DirectorShotSource.EffectiveDirector(shot)} <who> (campath_players lists them)");
                        return;
                    }
                    shot.SubjectId = followed;
                    print($"campath_shot: no player named; watching {host.DescribeSubject(followed)} (the followed player)");
                }
                break;
            }
            default:
                if (!ShotSourceRegistry.IsValidName(source) || !host.Sources.TryGet(source, out _))
                {
                    print($"campath_shot: unknown shot source '{CinematicScriptIo.Printable(source)}' (known: {string.Join(", ", host.Sources.Names)})");
                    return;
                }
                break;
        }

        CinematicScript s = EnsureScript(host, session, print);
        double now = host.ScreenTime;
        double start = now, end = double.NaN;
        while (i + 1 < a.Count)
        {
            string kw = a[i].ToLowerInvariant();
            if (kw == "from" && TryTime(a[i + 1], now, host, out double f)) start = f;
            else if (kw == "to" && TryTime(a[i + 1], now, host, out double t)) end = t;
            else
            {
                print($"campath_shot: unexpected '{CinematicScriptIo.Printable(a[i])}' (from <t>, to <t>)");
                return;
            }
            i += 2;
        }
        if (i < a.Count)
        {
            print($"campath_shot: unexpected '{CinematicScriptIo.Printable(a[i])}' (from <t>, to <t>)");
            return;
        }
        if (double.IsNaN(end))
        {
            // Until the shot it lands in would have ended (the rest of it is replaced), else the next shot, else the
            // end of the demo — "cut to this from here on".
            int at = s.ShotIndexAt(start);
            if (at >= 0 && s.Shots[at].Contains(start)) end = s.Shots[at].End;
            else if (at + 1 < s.Shots.Count) end = s.Shots[at + 1].Start;
            else end = host.PlayingDemo.DurationSeconds > start ? host.PlayingDemo.DurationSeconds : start + 10;
        }
        if (!(start >= 0) || !(end > start) || end > CinematicScriptIo.MaxTime)
        {
            print("campath_shot: the shot needs 0 ≤ from < to");
            return;
        }
        shot.Start = start;
        shot.End = end;
        if (source is ShotSourceNames.Cinematic or ShotSourceNames.Static)
        {
            if (host.CameraPose is not { } pose)
            {
                print("campath_shot: no camera yet");
                return;
            }
            if (!ValidAngles(pose.Angles, print))
                return;
            shot.Keys.Add(new PoseKey { Time = start, Position = pose.Origin, Angles = pose.Angles, Fov = pose.HasFov ? pose.Fov : 0f });
        }
        int index = s.InsertShot(shot);
        session.Dirty = true;
        print($"campath: shot {index} {ShotLine(host, shot)}");
    }

    private static bool IsTimeKeyword(string s) => s.Equals("from", StringComparison.OrdinalIgnoreCase) || s.Equals("to", StringComparison.OrdinalIgnoreCase);

    private static void ShotSet(Args a, ICampathHost host, CampathSession session, CinematicScript s, Action<string> print)
    {
        if (a.Count < 5 || !ShotArg(a, 2, s, session, host, required: true, out int n, print))
        {
            if (a.Count < 5) print("usage: campath_shot set <shot> <subject|view|fov|distance|height|smoothing|director> <value>");
            return;
        }
        CinematicShot shot = s.Shots[n];
        string field = a[3].ToLowerInvariant(), value = a[4];
        float f;
        switch (field)
        {
            case "subject":
                if (!host.TryResolveSubject(value, out int id, out string? err)) { print($"campath_shot: {err}"); return; }
                shot.SubjectId = id;
                break;
            case "view":
                if (value.Equals("firstperson", StringComparison.OrdinalIgnoreCase)) shot.View = FollowView.FirstPerson;
                else if (value.Equals("chase", StringComparison.OrdinalIgnoreCase)) shot.View = FollowView.Chase;
                else { print("campath_shot: view chase|firstperson"); return; }
                break;
            case "fov":
                if (!a.TryFloat(4, out f) || !ValidFov(f)) { print("campath_shot: fov 0 (the viewer's own) or 1-179"); return; }
                shot.Fov = f;
                break;
            case "distance":
                if (!a.TryFloat(4, out f) || f < 0 || f > CinematicScriptIo.MaxChaseDistance) { print($"campath_shot: distance 0-{CinematicScriptIo.MaxChaseDistance}"); return; }
                shot.ChaseDistance = f;
                break;
            case "height":
                if (!a.TryFloat(4, out f) || Math.Abs(f) > CinematicScriptIo.MaxChaseDistance) { print("campath_shot: height in units"); return; }
                shot.ChaseHeight = f;
                break;
            case "smoothing":
                if (!a.TryFloat(4, out f) || f < 0 || f > CinematicScriptIo.MaxChaseSmoothing) { print($"campath_shot: smoothing 0-{CinematicScriptIo.MaxChaseSmoothing} seconds"); return; }
                shot.ChaseSmoothing = f;
                break;
            case "director":
                if (!ShotSourceRegistry.IsValidName(value.ToLowerInvariant())) { print("campath_shot: bad director name"); return; }
                shot.Director = value.ToLowerInvariant();
                break;
            case "lookat":
            {
                // [T75] The whole shot's look-at: every key of a cinematic or static shot aims at the player (or none).
                if (!CampathPicker.HasKeys(shot)) { print("campath_shot: lookat is for cinematic and static shots (a follow, action or director shot has a subject)"); return; }
                int lookAt = 0;
                if (!value.Equals("none", StringComparison.OrdinalIgnoreCase) && !host.TryResolveSubject(value, out lookAt, out string? lookErr))
                {
                    print($"campath_shot: {lookErr}");
                    return;
                }
                foreach (PoseKey k in shot.Keys)
                    k.LookAtId = lookAt;
                break;
            }
            default:
                print($"campath_shot: unknown field '{CinematicScriptIo.Printable(field)}'");
                return;
        }
        session.Dirty = true;
        print($"campath: shot {n} {ShotLine(host, shot)}");
        if (host.Sources.TryGet(shot.Source, out IShotSource src) && src.Advise(shot, host.Sources) is { } advice)
            print($"  warning: {advice}");
    }

    // =====================================================================================
    //  Preview, record, goto
    // =====================================================================================

    private static void Play(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        // [T75] "toggle": one bindable key for the editor's Preview / Stop.
        if (a.Count > 1 && a[1].Equals("toggle", StringComparison.OrdinalIgnoreCase))
        {
            if (host.Previewing)
            {
                host.SetPreview(false);
                print("campath: preview stopped");
                return;
            }
            a = new Args(new[] { "campath_play" });
        }
        if (session.Script is not { Shots.Count: > 0 } s)
        {
            print("campath_play: the script has no shots");
            return;
        }
        IReplayTimeline? tl = host.Timeline;
        if (a.Count > 1 && tl is not null)
        {
            double target;
            if (a[1].Equals("start", StringComparison.OrdinalIgnoreCase))
                target = s.StartTime;
            else if (!TryTime(a[1], host.ScreenTime, host, out target))
            {
                print("usage: campath_play [start|<time>]");
                return;
            }
            tl.Seek(target);
        }
        if (tl is { Paused: true })
            tl.SetSpeed(Math.Abs(tl.Speed)); // resume forward
        host.SetPreview(true);
        print($"campath: previewing '{CinematicScriptIo.Printable(s.Name)}' ({Span(s)}); campath_stop to edit");
    }

    private static void Record(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        string verb = a.Count > 1 ? a[1].ToLowerInvariant() : "";
        if (verb == "cancel")
        {
            if (!session.Recording) { print("campath_record: not recording"); return; }
            int dropped = session.StopRecording().Count;
            print($"campath: recording cancelled ({dropped} samples dropped)");
            return;
        }
        if (verb == "stop")
        {
            if (!session.Recording) { print("campath_record: not recording"); return; }
            float posTol = a.Count > 2 && a.TryFloat(2, out float pt) && pt > 0 ? pt : PathDecimator.DefaultPositionTolerance;
            float angTol = a.Count > 3 && a.TryFloat(3, out float at) && at > 0 ? at : PathDecimator.DefaultAngleTolerance;
            List<PathSample> samples = session.StopRecording();
            if (samples.Count < 2 || !(samples[^1].Time > samples[0].Time))
            {
                print("campath: nothing recorded (the demo must play while you fly)");
                return;
            }
            List<int> kept = PathDecimator.Decimate(samples, posTol, angTol);
            var shot = new CinematicShot
            {
                Source = ShotSourceNames.Cinematic,
                Start = samples[0].Time,
                End = samples[^1].Time,
                Keys = PathDecimator.ToKeys(samples, kept),
            };
            CinematicScript s = EnsureScript(host, session, print);
            int index = s.InsertShot(shot);
            session.Dirty = true;
            print($"campath: baked {samples.Count} samples into {shot.Keys.Count} keys (±{posTol:0.##}u, ±{angTol:0.##}°) as shot {index} {ReplayCommandParsing.FormatTime(shot.Start)}-{ReplayCommandParsing.FormatTime(shot.End)}");
            return;
        }
        double hz = DefaultRecordHz;
        if (verb.Length > 0)
        {
            if (!a.TryFloat(1, out float h) || !(h >= 1) || h > 120)
            {
                print("usage: campath_record [hz 1-120] | stop [posTolerance] [angleTolerance] | cancel");
                return;
            }
            hz = h;
        }
        session.StartRecording(hz);
        print($"campath: recording the camera at {session.RecordHz:0.#} Hz of demo time — play the demo and fly; campath_record stop to bake keys");
    }

    private static void Goto(Args a, ICampathHost host, CampathSession session, Action<string> print)
    {
        if (session.Script is not { } s)
        {
            print("campath_goto: no script");
            return;
        }
        IReplayTimeline? tl = host.Timeline;
        if (a.Count > 2 && a[1].Equals("shot", StringComparison.OrdinalIgnoreCase))
        {
            if (!a.TryInt(2, out int n) || n < 0 || n >= s.Shots.Count)
            {
                print($"campath_goto: no shot '{a[2]}'");
                return;
            }
            if (tl is null) { print("not playing a demo"); return; }
            tl.Paused = true;
            tl.Seek(s.Shots[n].Start);
            print($"campath: at shot {n} ({ReplayCommandParsing.FormatTime(s.Shots[n].Start)}), paused");
            return;
        }
        if (a.Count < 2)
        {
            print("usage: campath_goto <key>|shot <n>");
            return;
        }
        if (!TryKeyRef(a[1], s, session, host, out int si, out int ki, out string? error))
        {
            print($"campath_goto: {error}");
            return;
        }
        if (tl is null) { print("not playing a demo"); return; }
        PoseKey k = s.Shots[si].Keys[ki];
        if (host.Previewing)
            host.SetPreview(false);
        tl.Paused = true;
        tl.Seek(k.Time);
        session.SelectedShot = si;
        if (!host.PlaceCamera(k.ToPose(), out string? placeError))
            print($"campath_goto: {placeError}");
        print($"campath: at key {si}.{ki} ({ReplayCommandParsing.FormatTime(k.Time)}), paused; shot {si} selected (campath_key set {ki} to re-key it)");
    }

    // =====================================================================================
    //  Parsing
    // =====================================================================================

    /// <summary>A time argument: <c>now</c>, or anything <c>demo_seek</c> takes; a leading sign is relative to
    /// <paramref name="relativeTo"/>.</summary>
    private static bool TryTime(string s, double relativeTo, ICampathHost host, out double t)
    {
        if (s.Equals("now", StringComparison.OrdinalIgnoreCase))
        {
            t = host.ScreenTime;
            return double.IsFinite(t);
        }
        double duration = host.Timeline?.Duration ?? host.PlayingDemo.DurationSeconds;
        return ReplayCommandParsing.TryParseSeek(s, relativeTo, duration, out t) && t >= 0 && t <= CinematicScriptIo.MaxTime;
    }

    private readonly struct Args
    {
        private readonly IReadOnlyList<string> _argv;
        public Args(IReadOnlyList<string> argv) => _argv = argv;
        public int Count => _argv.Count;
        public string this[int i] => i < _argv.Count ? _argv[i] : "";
        /// <summary>The command line, normalised (the unsaved-changes guard compares lines).</summary>
        public string Line => string.Join(' ', _argv).ToLowerInvariant();

        public bool TryFloat(int i, out float v)
        {
            v = 0f;
            return i < _argv.Count
                   && float.TryParse(_argv[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                   && float.IsFinite(v) && Math.Abs(v) <= CinematicScriptIo.MaxCoordinate;
        }

        public bool TryFloats(int first, int count, out float[] v)
        {
            v = new float[count];
            for (int i = 0; i < count; i++)
                if (!TryFloat(first + i, out v[i]))
                    return false;
            return true;
        }

        public bool TryInt(int i, out int v)
        {
            v = 0;
            return i < _argv.Count && int.TryParse(_argv[i], NumberStyles.None, CultureInfo.InvariantCulture, out v);
        }
    }
}

/// <summary>
/// [T75] Player lookup for the campath hosts: a recorded id or a name (case-insensitive, Quake colour codes
/// ignored; a unique prefix is enough when no name matches exactly). Godot-free so both hosts resolve alike.
/// </summary>
public static class CampathSubjects
{
    public static bool TryResolve(string who, IReadOnlyList<(int Id, string Name)> players, out int id, out string? error)
    {
        id = 0;
        error = null;
        string w = (who ?? "").Trim();
        if (w.Length == 0)
        {
            error = "no player named";
            return false;
        }
        if (int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0)
        {
            foreach ((int pid, _) in players)
                if (pid == n)
                {
                    id = n;
                    return true;
                }
            error = $"no recorded player with id {n} ({List(players)})";
            return false;
        }
        string want = StripColors(w);
        var exact = new List<int>();
        var prefix = new List<int>();
        foreach ((int pid, string name) in players)
        {
            string plain = StripColors(name);
            if (string.Equals(plain, want, StringComparison.OrdinalIgnoreCase))
                exact.Add(pid);
            else if (plain.StartsWith(want, StringComparison.OrdinalIgnoreCase))
                prefix.Add(pid);
        }
        List<int> pick = exact.Count > 0 ? exact : prefix;
        if (pick.Count == 1)
        {
            id = pick[0];
            return true;
        }
        error = pick.Count == 0
            ? $"no recorded player '{CinematicScriptIo.Printable(w)}' ({List(players)})"
            : $"'{CinematicScriptIo.Printable(w)}' matches several players; use the id ({string.Join(", ", pick)})";
        return false;
    }

    /// <summary>"3 (Pika)", or "3" for an id not in the list.</summary>
    public static string Describe(int id, IReadOnlyList<(int Id, string Name)> players)
    {
        foreach ((int pid, string name) in players)
            if (pid == id)
                return $"{id} ({CinematicScriptIo.Printable(StripColors(name))})";
        return id.ToString(CultureInfo.InvariantCulture);
    }

    private static string List(IReadOnlyList<(int Id, string Name)> players)
    {
        if (players.Count == 0)
            return "nobody recorded";
        var parts = new List<string>();
        foreach ((int pid, string name) in players)
            parts.Add($"{pid}={CinematicScriptIo.Printable(StripColors(name))}");
        return string.Join(", ", parts);
    }

    /// <summary>Remove Quake colour codes (<c>^7</c>, <c>^xRGB</c>).</summary>
    public static string StripColors(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '^' && i + 1 < s.Length)
            {
                if (char.IsAsciiDigit(s[i + 1]))
                {
                    i++;
                    continue;
                }
                if (s[i + 1] == 'x' && i + 4 < s.Length)
                {
                    i += 4;
                    continue;
                }
            }
            sb.Append(s[i]);
        }
        return sb.ToString().Trim();
    }
}
