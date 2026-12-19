using VortexArena.Net.Camera;
using VortexArena.Net.Capture;
using VortexArena.Net.Cinematic;

namespace VortexArena.Legacy.Replay;

/// <summary>[T65 x T75] What the legacy camera override does for a <c>.dem</c> capture (<see cref="LegacyCaptureView.TryPlan"/>).</summary>
/// <param name="Director">The director pinned for the whole capture; empty: the recording's own view.</param>
/// <param name="FollowId">The entity number the follow and action cameras watch (0: leave it).</param>
/// <param name="FreeFlyPose">Where a free-fly camera starts, or null.</param>
/// <param name="ScriptPath">The camera-path script to load (the "campath" director), or null.</param>
public readonly record struct LegacyCaptureViewPlan(string Director, int FollowId, ViewPose? FreeFlyPose, string? ScriptPath);

/// <summary>
/// [T65 x T75] A capture job's camera (<see cref="CaptureView"/>) over a DarkPlaces recording, Godot-free. The view is
/// fixed for the whole capture (video-capture.md §3a), as for a native demo; the differences are the recording's:
/// <c>auto</c> is the recording's own first-person view (a .dem has no roster to pick a "first player" from before it
/// plays, and its own view is what the recorder saw), and players are entity numbers 1..maxclients named by the
/// scoreboard (<see cref="CampathSubjects"/>, as <c>campath_*</c> resolves them).
/// </summary>
public static class LegacyCaptureView
{
    /// <param name="players">The scoreboard at the seek (entity number, name).</param>
    /// <param name="hasDirector">Whether the legacy camera override has a director by that name.</param>
    public static bool TryPlan(in CaptureView view, IReadOnlyList<(int Id, string Name)> players, Func<string, bool> hasDirector,
        out LegacyCaptureViewPlan plan, out string? error)
    {
        plan = default;
        error = null;
        int first = players.Count > 0 ? players.Min(p => p.Id) : 0;
        switch (view.Kind)
        {
            case CaptureViewKind.Auto:
                plan = new LegacyCaptureViewPlan("", 0, null, null);
                return true;
            case CaptureViewKind.Follow:
            case CaptureViewKind.FirstPerson: // `auto` is the recorder's own eye; another player's is not in a .dem
                if (!CampathSubjects.TryResolve(view.Argument, players, out int id, out error))
                    return false;
                plan = new LegacyCaptureViewPlan(FollowDirector.DirectorName, id, null, null);
                return true;
            case CaptureViewKind.FreeFly:
                plan = new LegacyCaptureViewPlan(FreeFlyDirector.DirectorName, 0, CaptureCameraSeam.FreeFlyPose(view), null);
                return true;
            case CaptureViewKind.Director:
                if (!hasDirector(view.Argument))
                {
                    error = $"unknown camera director '{view.Argument}' over a .dem";
                    return false;
                }
                // The follow and action cameras need someone to watch: the first player, as a native "auto" picks.
                plan = new LegacyCaptureViewPlan(view.Argument, first, null, null);
                if (first == 0 && view.Argument is FollowDirector.DirectorName or ActionCamDirector.DirectorName)
                {
                    error = $"the '{view.Argument}' camera needs a player and the recording has none at the capture's start";
                    return false;
                }
                return true;
            case CaptureViewKind.Script:
                if (string.IsNullOrWhiteSpace(view.Argument))
                {
                    error = "no camera-path script";
                    return false;
                }
                plan = new LegacyCaptureViewPlan(ScriptedDirector.DirectorName, first, null, view.Argument);
                return true;
            default:
                error = $"unsupported capture view {view}";
                return false;
        }
    }
}
