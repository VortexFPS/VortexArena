using System.Globalization;
using VortexArena.Net.Camera;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;

namespace VortexArena.Net.Capture;

/// <summary>[T65] What a camera-path script factory gets: the script, the replay timeline, and the camera host's
/// live sampler (which answers only for "now"; see <see cref="IEntitySampler.IsTimeAddressable"/>). [T75]
/// <paramref name="DemoPath"/> is the demo file being replayed, so the factory can open its own time-addressable
/// view of it (empty = unknown: the factory must then make do with the live sampler, and the capture refuses it).</summary>
public readonly record struct CaptureScriptRequest(string ScriptPath, IReplayTimeline Timeline, IEntitySampler LiveSampler,
    string DemoPath = "");

/// <summary>[T65] A bound camera-path script: the director to run, and the sampler it must be evaluated over
/// (null = the host's live one). A script that needs a demo-time-addressable sampler supplies it here.</summary>
public readonly record struct CaptureScriptBinding(ICameraDirector Director, IEntitySampler? Sampler);

/// <summary>
/// [T65] How a capture picks its camera, Godot-free. Most views map onto directors that already exist (Follow,
/// FreeFly, any registered name). Camera-path scripts are a SEAM: T75 assigns <see cref="ScriptDirectorFactory"/>
/// (VortexArena.Net.Cinematic.CinematicCapture.Install, at process start) and the capture runs its director with no
/// capture change. A build without it fails a <c>--capture-script</c> run with a clear message instead of capturing
/// the wrong camera.
/// </summary>
public static class CaptureCameraSeam
{
    /// <summary>
    /// Set by the camera-path work (T75): build the director for a <c>.xgcs</c> script, or return null when the
    /// script is unusable (the factory logs why). The capture refuses a binding that cannot be evaluated
    /// deterministically (<see cref="CameraDirectorCore.CanEvaluateDeterministically"/>): a scripted capture must be
    /// a pure function of demo time, or two renders of one script would differ.
    /// </summary>
    /// <remarks>Assign it at process start (Main), not from a match: the capture runner, which has no match, reads it
    /// too, to refuse a script job before launching a render child for it.</remarks>
    public static Func<CaptureScriptRequest, CaptureScriptBinding?>? ScriptDirectorFactory { get; set; }

    /// <summary>
    /// [T75] The demo-time span a camera-path script covers (its first shot's start to its last shot's end), or null
    /// when the script is unreadable or empty. A script capture with neither <c>--capture-range</c> nor a bookmark
    /// renders this span instead of the whole demo (video-capture.md §11.4). Set with
    /// <see cref="ScriptDirectorFactory"/>; the runner reads it before launching a render child.
    /// </summary>
    public static Func<string, CaptureTimeRange?>? ScriptSpanResolver { get; set; }

    /// <summary>The refusal while <see cref="ScriptDirectorFactory"/> is unset.</summary>
    public const string ScriptsUnavailable =
        "camera-path scripts (.xgcs, T75) are not implemented in this build; capture with --capture-view instead";

    /// <summary>Bind a script view through the factory and check it is deterministic.</summary>
    public static bool TryBindScript(in CaptureScriptRequest request, out CaptureScriptBinding binding, out string? error)
    {
        binding = default;
        error = null;
        if (ScriptDirectorFactory is not { } factory)
        {
            error = ScriptsUnavailable;
            return false;
        }
        if (factory(request) is not { } bound)
        {
            error = $"camera-path script '{request.ScriptPath}' could not be loaded";
            return false;
        }
        IEntitySampler sampler = bound.Sampler ?? request.LiveSampler;
        if (!CameraDirectorCore.CanEvaluateDeterministically(bound.Director, sampler))
        {
            error = $"camera director '{bound.Director.Name}' is not deterministic under capture "
                    + $"(time-pure: {bound.Director.IsTimePure}, time-addressable sampler: {sampler.IsTimeAddressable})";
            return false;
        }
        binding = bound;
        return true;
    }

    /// <summary>
    /// The replay-side net id to follow for <c>follow:&lt;who&gt;</c>: a net id in the recorded roster, or a roster name
    /// (case-insensitive, colour codes ignored). Recorded ids are remapped into the replay range
    /// (<see cref="DemoPlayback.RemapId"/>), which is what the camera's sampler sees.
    /// </summary>
    public static bool TryResolveFollow(string who, IReadOnlyList<DemoRosterEntry> roster, out int replayId, out string? error)
    {
        replayId = 0;
        error = null;
        string w = who.Trim();
        if (int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id > 0)
        {
            // Only a recorded player: an id that is not in the roster would pin the Follow director (and the
            // fallback) on an entity that never appears, and the capture would "succeed" with a lost camera.
            if (!roster.Any(e => e.NetId == id))
            {
                error = $"no recorded player with net id {id} (roster: {RosterList(roster)})";
                return false;
            }
            replayId = DemoPlayback.RemapId(id);
            return true;
        }
        var matches = roster.Where(e => string.Equals(StripColors(e.Name), StripColors(w), StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1)
        {
            replayId = DemoPlayback.RemapId(matches[0].NetId);
            return true;
        }
        error = matches.Count == 0
            ? $"no recorded player '{w}' (roster: {RosterList(roster)})"
            : $"player name '{w}' is ambiguous; use the net id ({string.Join(", ", matches.Select(e => e.NetId))})";
        return false;
    }

    /// <summary>Bind a named director or a player view. The roster includes observers and late joiners,
    /// so follow needs a recorded player entity in the clip, not just a name or a plausible net id.
    /// Only auto may fall back to free flight when the clip has no players.</summary>
    public static bool TryBindDirector(CaptureRenderJob job, CameraDirectorCore core, DemoPlayback? scan,
        out string name, out string? error)
    {
        CaptureView view = job.View;
        name = FollowDirector.DirectorName;
        error = null;
        if (view.Kind == CaptureViewKind.Director)
        {
            if (!core.TryGet(view.Argument, out ICameraDirector director))
            {
                error = $"unknown camera director '{view.Argument}' (registered: {string.Join(", ", core.Names)})";
                return false;
            }
            name = director.Name;
            if (name != FollowDirector.DirectorName)
                return true;
        }
        if (scan is null)
        {
            error = $"cannot check recorded players for {view}: the demo could not be opened for scanning";
            return false;
        }
        int requested = 0;
        if (view.Kind is CaptureViewKind.Follow or CaptureViewKind.FirstPerson)
        {
            if (!TryResolveFollow(view.Argument, scan.Header.Roster, out requested, out error))
                return false;
            if (!ReplayFollowWire.IsFollowableId(requested))
            {
                error = $"{view}: invalid recorded player id";
                return false;
            }
        }
        int id;
        try
        {
            id = CaptureAssetScan.FindFollowTarget(scan, job, requested);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            error = $"cannot check recorded players for {view}: {ex.Message}";
            return false;
        }
        if (id == 0)
        {
            if (view.Kind != CaptureViewKind.Auto)
            {
                error = requested != 0
                    ? $"{view}: the recorded player has no player entity in this clip"
                    : "director:follow needs a recorded player, but none appears in this clip";
                return false;
            }
            name = FreeFlyDirector.DirectorName;
        }
        core.FollowedId = id;
        return true;
    }

    /// <summary>The <c>freefly:x y z pitch yaw</c> pose in Quake space, or null for a bare <c>freefly</c>.</summary>
    public static ViewPose? FreeFlyPose(in CaptureView view)
    {
        if (view.Kind != CaptureViewKind.FreeFly || view.Argument.Length == 0
            || !CaptureView.TryParsePose(view.Argument, out var p))
            return null;
        return new ViewPose(new System.Numerics.Vector3(p.X, p.Y, p.Z), new System.Numerics.Vector3(p.Pitch, p.Yaw, 0f));
    }

    private static string RosterList(IReadOnlyList<DemoRosterEntry> roster)
        => roster.Count == 0 ? "empty" : string.Join(", ", roster.Select(e => $"{e.NetId}={StripColors(e.Name)}"));

    private static string StripColors(string s)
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
