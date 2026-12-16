using VortexArena.Common.Diagnostics;
using VortexArena.Game.Menu;
using VortexArena.Net;

namespace VortexArena.Game;

// [T80] Private match servers and relays, Shell side (planning/specs/demo-replay-and-spectator.md §18.2): the
// --password / --spectate boot flags and following a server's redirect to its relay.
public partial class Shell
{
    /// <summary>CLI <c>--password &lt;text&gt;</c>: the join password for this run, applied to the <c>password</c>
    /// cvar after the config tree loads. Not saved: <c>password</c> is not an archived cvar.</summary>
    public string? BootPassword { get; set; }

    /// <summary>CLI <c>--spectate</c>: connect as a spectator only (<c>cl_connect_spectate 1</c>) for this run.</summary>
    public bool BootSpectate { get; set; }

    /// <summary>The loop guard for server redirects, one trail per connect the player asked for.</summary>
    private readonly RedirectTrail _redirectTrail = new(VortexArena.Game.Net.NetGame.DefaultPort);

    /// <summary>Apply <see cref="BootPassword"/> / <see cref="BootSpectate"/> after the <c>--cvar</c> pins, so the
    /// dedicated flag wins over a generic pin of the same cvar, like every other dedicated flag.</summary>
    private void ApplyJoinAccessFlags()
    {
        if (BootPassword is { } password)
        {
            MenuState.Cvars.Set("password", password);
            Log.Info("[shell] --password set (value not logged)");
        }
        if (BootSpectate)
        {
            MenuState.Cvars.Set("cl_connect_spectate", "1");
            Log.Info("[shell] --spectate: connecting as a spectator");
        }
    }

    /// <summary>
    /// The server at <paramref name="from"/> redirected <paramref name="net"/>'s client to <paramref name="target"/>
    /// (its relay). Follow it with a fresh session unless the trail says it is a loop or one hop too many, in
    /// which case it fails like any refusal, with both the server's reason and the guard's.
    /// </summary>
    private void HandleRedirect(VortexArena.Game.Net.NetGame net, string target, string reason, string from)
    {
        if (net != _netGame)
            return; // superseded by a newer match
        if (!_redirectTrail.TryFollow(target, out string refusal))
        {
            HandleConnectionFailed(net, string.IsNullOrWhiteSpace(reason) ? refusal : $"{reason} {refusal}", from);
            return;
        }
        Log.Info($"[Shell] {from} redirected to {target}: {reason}");
        ConnectToServer(target, followingRedirect: true);
    }
}
