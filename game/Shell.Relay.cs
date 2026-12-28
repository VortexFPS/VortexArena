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

    /// <summary>The loop guard for server redirects, one trail per connect the player asked for. A redirect to a
    /// host NAME is resolved (bounded by <see cref="RedirectTrail.DefaultResolveTimeout"/>) and checked against
    /// the local-network rule before it is followed, and the connect goes to the checked address.</summary>
    private readonly RedirectTrail _redirectTrail = new(VortexArena.Game.Net.NetGame.DefaultPort)
    {
        Resolver = RedirectTrail.DnsResolver(RedirectTrail.DefaultResolveTimeout),
    };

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
        if (_redirectTrail.OnRedirect(target, reason, out string connectTo) is { } failure)
        {
            HandleConnectionFailed(net, failure, from);
            return;
        }
        Log.Info(connectTo == target
            ? $"[Shell] {from} redirected to {target}: {reason}"
            : $"[Shell] {from} redirected to {target} ({connectTo}): {reason}");
        ConnectToServer(connectTo, followingRedirect: true);
    }

    // =====================================================================================
    //  [T80 F2] The relay process (--relay)
    // =====================================================================================

    /// <summary>CLI <c>--relay [upstream]</c>: run as a relay. Implies a dedicated, client-less process. The optional
    /// address is the only match server allowed to push here (else <c>sv_relay_upstream</c>, else any server that
    /// proves <c>sv_relay_key</c>).</summary>
    public bool BootRelay { get; set; }

    /// <summary>CLI <c>--relay [upstream]</c>'s address, or null.</summary>
    public string? BootRelayUpstream { get; set; }

    /// <summary>CLI <c>--relay-listen &lt;port&gt;</c>: the uplink port (else <c>sv_relay_listen_port</c>).</summary>
    public int? BootRelayListenPort { get; set; }

    private VortexArena.Game.Net.RelayService? _relay;

    /// <summary>
    /// Start the relay: open the uplink port and wait for the match server. Every new stream (re)boots the viewer
    /// host (<see cref="StartRelayHost"/>) on the stream's map; between streams nothing is hosted. An unusable port
    /// exits like a dedicated server whose port is taken (DS-4).
    /// </summary>
    private void StartRelay()
    {
        int port = BootRelayListenPort
                   ?? (MenuState.Cvars.Has("sv_relay_listen_port") ? (int)MenuState.Cvars.GetFloat("sv_relay_listen_port") : 0);
        if (port is <= 0 or > 65535)
            port = VortexArena.Game.Net.RelayEnetLinkFactory.DefaultUplinkPort;
        _relay = new VortexArena.Game.Net.RelayService
        {
            Name = "Relay",
            ProcessMode = ProcessModeEnum.Always,
            Cvars = () => MenuState.Cvars,
            Upstream = BootRelayUpstream ?? "",
            ListenPort = port,
            StreamStarted = StartRelayHost,
        };
        AddChild(_relay);
        if (!_relay.Start())
        {
            Log.Severe($"[Shell] the relay cannot listen on UDP {port}; exiting (DS-4 exit 2 = UDP port in use).");
            GetTree().Quit(HostPortInUseExit);
        }
    }

    /// <summary>
    /// Boot the first viewer server, or replace one whose delayed ending and map-transition grace are complete.
    /// </summary>
    private async void StartRelayHost(VortexArena.Game.Net.RelayHostContext host)
    {
        Log.Info($"[Shell] relay: hosting stream {host.Stream.Id} on {host.Stream.Header.MapName}");
        TeardownGame();
        int hostPort = ResolveHostPort();
        if (hostPort < 0)
        {
            Log.Severe("[Shell] the relay cannot host its viewers without a port; exiting (DS-4 exit 2 = UDP port in use).");
            GetTree().Quit(HostPortInUseExit);
            return;
        }
        var net = new VortexArena.Game.Net.NetGame
        {
            Name = "RelayHost",
            ProcessMode = ProcessModeEnum.Always,
        };
        net.ConfigureRelay(host, MenuState.Vfs, MenuState.Cvars, hostPort);
        net.OnConnectionFailed = reason => HandleConnectionFailed(net, reason, "relay");
        WireConsoleToNet(net);
        net.MapChangeRequested += (_, _, _, _, _, _) =>
        {
            if (_netGame == net && host.Viewers.NextStream is { } next)
                _relay?.Present(next);
        };
        _netGame = net;
        await WaitForFramePainted();
        if (_netGame != net) return; // superseded by a newer stream while we waited
        AddChild(net);
    }
}
