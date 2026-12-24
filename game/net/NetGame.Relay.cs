using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using VortexArena.Net.Replay;
using VortexArena.Server;

namespace VortexArena.Game.Net;

// [T80] Private match servers and their relays: the NetGame side of planning/specs/demo-replay-and-spectator.md
// §18. Kept in its own partial so it does not interleave with NetGame.cs, which merges from main often.
public sealed partial class NetGame
{
    /// <summary>
    /// [T80] Callback (owned by <see cref="Shell"/>) invoked once when the server redirected this client to its
    /// relay instead of admitting it: <c>(address, reason)</c>. Shell decides whether to follow it (its
    /// <see cref="RedirectTrail"/> refuses loops) and starts a fresh client session there. Null = treat the
    /// redirect as an ordinary refusal.
    /// </summary>
    internal Action<string, string>? OnRedirect { get; set; }

    /// <summary>[T80] This session follows a server's redirect (set by Shell before the connect). It then connects
    /// as a spectator and never offers the saved password (<see cref="RedirectTrail.JoinSettings"/>).</summary>
    internal bool FollowingRedirect { get; set; }

    /// <summary>[T80] Copy the join settings onto a new client before it handshakes: the <c>password</c> cvar and
    /// whether to connect as a spectator (<c>cl_connect_spectate</c>), or the redirect-follow settings.</summary>
    private void ConfigureJoinAccess(ClientNet client)
    {
        string password = _sharedCvars?.GetString("password") ?? "";
        bool spectate = _sharedCvars is { } cv && cv.GetFloat("cl_connect_spectate") != 0f;
        (client.Password, client.Intent) = RedirectTrail.JoinSettings(password, spectate, FollowingRedirect);
    }

    /// <summary>[T80] Called from <see cref="CheckConnectionFailure"/> before the reject check. True when the server
    /// redirected us and the redirect was handed on (to <see cref="OnRedirect"/>, or failed as a refusal); the
    /// connection watchdog then stops for this instance, exactly as for a reject.</summary>
    private bool TryHandleRedirect()
    {
        if (_client?.RedirectAddress is not { } address)
            return false;
        string reason = _client.RedirectReason;
        if (OnRedirect is not { } redirect)
        {
            FailConnection(string.IsNullOrWhiteSpace(reason)
                ? $"The server sent you to {address}."
                : $"{reason} ({address})");
            return true;
        }
        _connectFailed = true; // stop polling this instance until Shell takes it down
        GD.Print($"[NetGame] redirected to {address}: {reason}");
        // Deferred: the handler tears this node down and builds the next session, which must not happen from
        // inside this node's own _Process.
        Callable.From(() => redirect(address, reason)).CallDeferred();
        return true;
    }

    // =====================================================================================
    //  [T80 F2] The match server's uplink: push the omniscient feed to the relay
    // =====================================================================================

    private RelayUplink? _relayUplink;
    // The uplink's sink is in the server's tap (only while sv_relay_uplink is set). Written on main, read by
    // RefreshDemoSink on the sim thread (posted through RunOnSimThread), hence volatile.
    private volatile bool _relaySinkAttached;
    private readonly System.Diagnostics.Stopwatch _relayWall = System.Diagnostics.Stopwatch.StartNew(); // capture-audit: relay uplink pacing: network only, never in a render child

    /// <summary>[T80 F2] <c>--relay</c> on the command line: this process is a relay, a dedicated host with no local
    /// client (see <see cref="DedicatedRequested"/>).</summary>
    public static bool RelayRequested => Array.IndexOf(OS.GetCmdlineArgs(), "--relay") >= 0;

    /// <summary>What the uplink reads from this match: the cvars (live, so an operator can change the relay settings
    /// mid-match) and the demo header. Main thread.</summary>
    private sealed class RelayUplinkHost : IRelayUplinkHost
    {
        private readonly NetGame _g;

        public DemoRecordingTiming Timing { get; }

        public RelayUplinkHost(NetGame g)
        {
            _g = g;
            Timing = g.RecordingTiming();
        }

        private VortexArena.Common.Services.ICvarService? Cvars => (VortexArena.Common.Services.ICvarService?)_g._sharedCvars ?? _g._serverWorld?.Services.Cvars;

        private string Str(string name) => Cvars is { } cv && cv.Has(name) ? cv.GetString(name) : "";

        private float Num(string name) => Cvars is { } cv && cv.Has(name) ? cv.GetFloat(name) : 0f;

        public string UplinkAddress => Str("sv_relay_uplink");
        public string Key => Str("sv_relay_key");
        public RelayStreamConfig StreamConfig => RelayStreamConfig.FromCvars(Num("sv_relay_delay"), Num("sv_relay_delay_min"), Num("sv_relay_chat"));
        public DemoHeaderInfo BuildHeader() => _g.BuildDemoHeader(DemoKind.Relay, Timing);
        public string ServerName => _g._serverName;
        public string Map => _g._map;
        public string Gametype => _g._gametype;
    }

    /// <summary>
    /// [T80 F2] Attach the relay uplink to a freshly booted match server (never a replay or relay host). It costs
    /// nothing while <c>sv_relay_uplink</c> is empty: the sink stays disabled and the pump returns at once. Called from
    /// <see cref="SetupDemoHooks"/>, after the recorder hooks, so the fan-out sees both.
    /// </summary>
    private void SetupRelayUplink()
    {
        if (IsReplay || _server is null || _serverWorld is null)
            return;
        var host = new RelayUplinkHost(this);
        _relayUplink = new RelayUplink(host, new RelayEnetLinkFactory(), NetProtocol.BuildParity(),
            host.Timing.TickRate, host.Timing.KeyframeIntervalSeconds, jitterSeed: null)
        {
            Log = msg => GD.Print(msg),
            SpectatorChat = OnRelaySpectatorChat,
        };
        RefreshDemoSink();
    }

    /// <summary>[T80 F2] The server's demo tap: the recording (if any) and the relay uplink (while
    /// <c>sv_relay_uplink</c> is set), each with its own chat policy (<see cref="DemoSinkFanOut"/>). With neither, the
    /// tap is null and the broadcast skips every demo encode, as before relays existed.
    /// <para>Only ever on the thread that owns the tap: the sim thread (sv_autodemo hooks), under the sim gate (a
    /// console <c>record</c>), single-threaded, or after the worker join. The main-thread pump goes through
    /// <see cref="ServerNet.RunOnSimThread"/> instead: a bare main-thread write could null the tap between a
    /// worker's null check and its call, or overwrite a recorder the worker just installed (lost update).</para></summary>
    private void RefreshDemoSink()
    {
        if (_server is null)
            return;
        _server.DemoSink = DemoSinkFanOut.Combine(_demoRecorder, _relaySinkAttached ? _relayUplink?.Sink : null);
    }

    /// <summary>[T80 F2] Per frame on the main thread (ENet's thread): connect, handshake, send the staged feed under
    /// the ack window, read acks and spectator chat. Nested under <c>ng.process</c> (not a node of its own), so its
    /// scope is not a top-level one.</summary>
    private void PumpRelayUplink()
    {
        if (_relayUplink is null)
            return;
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("relay.uplink");
        if (((VortexArena.Common.Services.ICvarService?)_sharedCvars ?? _serverWorld?.Services.Cvars) is { } cv)
        {
            if (cv.Has("sv_relay_chat_rate"))
                _relayUplink.ChatLimiter.Rate = cv.GetFloat("sv_relay_chat_rate");
            if (cv.Has("sv_relay_chat_burst"))
                _relayUplink.ChatLimiter.Burst = cv.GetFloat("sv_relay_chat_burst");
        }
        _relayUplink.Pump(_relayWall.Elapsed.TotalSeconds);
        // Attached while an uplink is configured, link up or not: the sink keeps the newest state blocks while the
        // link is down, so a relay that connects mid-match gets the scoreboard at once.
        bool attach = _relayUplink.Phase != RelayUplinkPhase.Off;
        if (attach != _relaySinkAttached)
        {
            _relaySinkAttached = attach;
            // Recomputed on the sim thread from the fields as they stand THEN (so a recorder the worker installed in
            // between is kept); inline when single-threaded.
            _server?.RunOnSimThread(RefreshDemoSink);
        }
    }

    /// <summary>[T80 F2] Say goodbye to the relay (map change, quit). After the sim worker is joined, so no tap is
    /// mid-encode.</summary>
    private void ShutdownRelayUplink()
    {
        if (_relayUplink is null)
            return;
        _relayUplink.Close("match server closing (map change or shutdown)", _relayWall.Elapsed.TotalSeconds);
        _relayUplink = null;
        _relaySinkAttached = false;
        RefreshDemoSink();
    }

    /// <summary>[T80 F2] A relay spectator's line, already through the policy and the aggregate rate limit: show it to
    /// everyone here, marked as from the relay. Posted to the sim thread (the peer table is the worker's).</summary>
    private void OnRelaySpectatorChat(string sender, string text)
    {
        string line = RelaySpectatorChatFormat.Format(sender, text);
        GD.Print(line);
        ServerNet? server = _server;
        server?.RunOnSimThread(() => server.BroadcastPrint(line + "\n"));
    }

    /// <summary>[T80 F2] <c>relay_status</c>: where the uplink stands.</summary>
    private void RegisterRelayCommands(Commands cmd)
    {
        cmd.Register("relay_status", "relay_status — show the relay uplink (match server) or the relay's stream (relay)", ctx =>
        {
            if (_relayHost is { } host)
            {
                foreach (string line in host.Describe())
                    ctx.Print(line);
                return true;
            }
            if (_relayUplink is not { } up)
            {
                ctx.Print("no relay uplink on this host");
                return true;
            }
            ctx.Print($"relay uplink: {up.Phase}" + (up.LastStatus.Length > 0 ? $" ({up.LastStatus})" : ""));
            if (up.Phase == RelayUplinkPhase.Streaming)
                ctx.Print($"  stream {up.StreamId}, {up.InFlightBytes / 1024} KiB in flight, {up.Sink.Drops} resyncs, {up.ChatRefused} spectator lines refused");
            return true;
        });
    }

    // =====================================================================================
    //  [T80 F2] The relay host: viewers watch the stream the relay receives
    // =====================================================================================

    private RelayHostContext? _relayHost;

    /// <summary>
    /// [T80 F2] Configure this node as a RELAY HOST for <paramref name="host"/>'s stream: a dedicated replay host on the
    /// stream's map whose entities come from the relay's buffer, delayed, with per-viewer DVR
    /// (planning/specs/demo-replay-and-spectator.md §18.5). Viewers connect to it like to any server.
    /// </summary>
    internal void ConfigureRelay(RelayHostContext host, VortexArena.Formats.Vfs.VirtualFileSystem? vfs,
        VortexArena.Engine.Simulation.CvarService? cvars, int port)
    {
        DemoHeaderInfo h = host.Stream.Header;
        string name = string.IsNullOrWhiteSpace(host.Stream.Hello.ServerName) ? "match" : host.Stream.Hello.ServerName;
        ConfigureListenServer(h.MapName, h.Gametype, botCount: 0, port: port, playerName: "relay",
            serverName: $"{name} (relay)", vfs: vfs, cvars: cvars);
        _relayHost = host;
    }

    /// <summary>Install the relay's viewers as the replay source and router. True when this is a relay host (the file
    /// replay branch of <see cref="SetupDemoHooks"/> is then skipped).</summary>
    private bool SetupRelayHost()
    {
        if (_relayHost is not { } host || _server is null)
            return false;
        if (!DemoEventControlBytesMatch())
            GD.PrintErr("[relay] DemoEventIndex control bytes no longer match NetControl — relayed sound loops will not follow their entities.");
        host.Viewers.Log = msg => GD.Print(msg);
        host.Viewers.RebuildWindowSeconds = SeekRebuildWindow();
        _server.ReplaySource = host.Viewers;
        _serverWorld!.Clients.WatchOnly = true; // nobody gets a body in a relay's world
        _serverWorld.Commands.Register("map", "a relay follows its match stream", ctx =>
        {
            ctx.Print("a relay follows its match stream; change the map on the match server");
            return true;
        });
        _server.ReplayRouter = host.Viewers;
        // [T80] The viewers' control bars. Fresh per viewer server: peer ids restart with it, and a stale schedule
        // would skip a new viewer's first marker list.
        _relayTimeline = new RelayTimelinePublisher(host.Viewers);
        _server.RelayTimeline = _relayTimeline;
        _server.RelayInfo = host.AddServerInfo;
        GD.Print($"[relay] serving stream {host.Stream.Id} ('{host.Stream.Hello.ServerName}', map {host.Stream.Header.MapName}) "
                 + $"with a {host.Stream.Config.DelaySeconds:0.#} s delay");
        return true;
    }

    /// <summary>Per frame, before the server tick: advance the shared live playhead and every DVR viewer. Nested
    /// under <c>replay.drive</c>.</summary>
    private void DriveRelayHost(float dt)
    {
        if (_relayHost is not { } host)
            return;
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("relay.drive");
        host.ApplySettings();
        host.Viewers.RebuildWindowSeconds = SeekRebuildWindow();
        host.Viewers.ChatRebuildSeconds = VortexArena.Game.Hud.ChatPanel.CurrentRebuildWindow;
        host.Viewers.Tick(dt);
        // DispatchPendingMapChange announces reliably after the server tick and keeps this host serving during
        // the normal reconnect grace. Shell then boots the queued relay, not a fresh listen server.
        if (_pendingChange is null && host.Viewers.NextStream is { } next)
            QueueChange(new LevelChange(next.Header.MapName, next.Header.Gametype));
        if (_relayTimeline is not null && _serverWorld?.Services.Cvars is { } cv && cv.Has("sv_relay_timeline_rate"))
            _relayTimeline.SetRate(cv.GetFloat("sv_relay_timeline_rate"));
    }

    // =====================================================================================
    //  [T80] A remote relay viewer's control bar
    // =====================================================================================

    private RelayTimelinePublisher? _relayTimeline; // relay host: schedules each viewer's timeline message

    /// <summary>
    /// [T80] Per frame on a client watching a relay that sends its timeline (<see cref="ClientNet.RelayTimeline"/>):
    /// send a coalesced scrub, and the first time, build the same replay control bar a local replay has, over the
    /// proxy. Every button and key is a <c>demo_*</c> line through the console, which a pure client forwards to the
    /// relay as a client command; the scrub goes through the proxy (clamped to the buffer, rate-limited). Nested
    /// under <c>ng.process</c>; the bar's own per-frame work is its registered <c>replay.bar</c> scope.
    /// </summary>
    private void PumpRelayViewerBar()
    {
        if (_client?.RelayTimeline is not { } proxy || IsReplay)
            return;
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("relay.viewerbar");
        proxy.Pump();
        if (_replayBar is not null)
            return;
        var layer = new CanvasLayer { Name = "RelayViewerUi", Layer = 6 };
        AddChild(layer);
        _replayBar = new VortexArena.Game.Hud.ReplayControlBar
        {
            Name = "ReplayControlBar", Timeline = proxy, Keys = _replayKeys, RunCommand = line => RunCommand?.Invoke(line),
            AboveHud = () => _client?.SpectatingNetId is > 0,
        };
        ConfigureReplayEventStrip(_replayBar); // [match events] the relay's events, sent incrementally
        layer.AddChild(_replayBar);
    }

    /// <summary>[T80 F2] On a relay host, a viewer's public (or spectator) line goes on to the players when the match
    /// allows it. The relay's own chat flood rules (Chat.Say) already ran per viewer.</summary>
    private void HookRelayHostChat()
    {
        if (_relayHost is not { } host || _serverWorld is null)
            return;
        _serverWorld.Commands.ChatRecorded = (teamsay, line) =>
        {
            if (teamsay > 0)
                return; // a team line on the relay is a relay-internal thing
            (string sender, string text) = RelaySpectatorChatFormat.Split(line);
            host.Ingest.SendSpectatorChat(host.Stream, sender, text);
        };
    }

    /// <summary>
    /// [T80 F2] The timeline a time-control command moves. The host console (a local replay, or its operator) moves
    /// the replay's own timeline. A remote client moves nothing, except on a relay host, where it moves ITS OWN
    /// timeline; that is also why these verbs are client-callable (<c>ClientCommandRegistry</c>).
    /// </summary>
    private IReplayTimeline? TimelineFor(CommandContext ctx, out string? refusal)
    {
        refusal = null;
        if (_relayHost is { } host)
        {
            int peer = _server?.PeerIdForPlayer(ctx.Caller) ?? -1;
            if (peer < 0)
            {
                refusal = "the relay's live timeline follows the match; each viewer controls their own (demo_seek, demo_pause, demo_live)";
                return null;
            }
            return host.Viewers.TimelineFor(peer);
        }
        if (!ctx.IsServerConsole)
        {
            refusal = "only the host controls this replay's time";
            return null;
        }
        return _demoPlayback;
    }

    /// <summary>[T80 F2] Why the last relay time control was refused (the cap, the delay), echoed to the viewer.</summary>
    private void ReportRelayRefusal(CommandContext ctx)
    {
        if (TakeRelayRefusal(ctx) is { } why)
            ctx.Print(why);
    }

    /// <summary>[T80 F2] Take (and clear) why the caller's last relay time control was refused; null when nothing was
    /// refused or this is not a relay host. The bookmark jump prints it in place of its own seek-failure line.</summary>
    private string? TakeRelayRefusal(CommandContext ctx)
        => _relayHost is { } host && _server?.PeerIdForPlayer(ctx.Caller) is int peer and >= 0
           && host.Viewers.TakeRefusal(peer) is { Length: > 0 } why ? why : null;

    /// <summary>[T80 F2] The playback whose markers a viewer browses: their DVR, else the shared live one. On a relay
    /// it only ever holds the markers the delay has reached (RelayFrameBuffer.VisibleMarkers).</summary>
    private DemoPlayback? MarkerPlaybackFor(CommandContext ctx)
    {
        if (_relayHost is not { } host)
            return _demoPlayback;
        int peer = _server?.PeerIdForPlayer(ctx.Caller) ?? -1;
        return (peer >= 0 ? host.Viewers.PrivateSourceFor(peer) as DemoPlayback : null) ?? host.Viewers.Live;
    }

    /// <summary>[T80 F2] <c>demo_live</c>: a relay viewer goes back to the live (delayed) picture.</summary>
    private void RegisterRelayViewerCommands(Commands cmd)
    {
        cmd.Register("demo_live", "demo_live — on a relay: leave your rewind or pause and go back to the live picture", ctx =>
        {
            if (CaptureOwnsPlayhead(ctx, "demo_live")) // [T65] guarded like every playhead command
                return true;
            if (_relayHost is not { } host)
            {
                ctx.Print("demo_live is for relay viewers");
                return true;
            }
            int peer = _server?.PeerIdForPlayer(ctx.Caller) ?? -1;
            if (peer < 0)
            {
                ctx.Print("the relay's live timeline follows the match; viewers go live with demo_live");
                return true;
            }
            ctx.Print(host.Viewers.GoLive(peer) ? "back to live" : "already live");
            return true;
        });
    }
}

/// <summary>
/// [T80 F2] What a relay host NetGame needs from the relay service that outlives it (the service keeps receiving
/// across viewer-host reboots): the stream, its viewers and the ingest (for chat going up). Built by
/// <see cref="RelayService"/>.
/// </summary>
internal sealed class RelayHostContext
{
    public RelayHostContext(RelayStream stream, RelayViewers viewers, RelayIngest ingest, Func<VortexArena.Engine.Simulation.CvarService?> cvars)
    {
        Stream = stream;
        Viewers = viewers;
        Ingest = ingest;
        _cvars = cvars;
    }

    private readonly Func<VortexArena.Engine.Simulation.CvarService?> _cvars;

    public RelayStream Stream { get; }

    public RelayViewers Viewers { get; }

    public RelayIngest Ingest { get; }

    /// <summary>The relay cvars, applied each frame so an operator can tune them live.</summary>
    public void ApplySettings()
    {
        if (_cvars() is not { } cv)
            return;
        if (cv.Has("sv_relay_dvr_seconds"))
            Viewers.DvrSeconds = Math.Clamp(cv.GetFloat("sv_relay_dvr_seconds"), 0f, 6f * 3600f);
        if (cv.Has("sv_relay_dvr_viewers"))
            Viewers.MaxDvrViewers = Math.Clamp((int)cv.GetFloat("sv_relay_dvr_viewers"), 0, 1024);
        if (cv.Has("sv_relay_buffer_mb"))
            Viewers.MaxBufferBytes = (long)Math.Clamp(cv.GetFloat("sv_relay_buffer_mb"), 16f, 64f * 1024f) * 1024 * 1024;
        if (cv.Has("sv_relay_catchup"))
            Viewers.Clock.CatchupRate = cv.GetFloat("sv_relay_catchup");
    }

    /// <summary>The relay host's server-browser keys: what it relays, and the delay (so a browser can say "30 s
    /// behind").</summary>
    public void AddServerInfo(Dictionary<string, string> info)
    {
        info["vx_relay_of"] = Stream.Hello.ServerName;
        info["vx_relay_delay"] = ((int)Math.Round(Stream.Config.DelaySeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public IEnumerable<string> Describe()
    {
        yield return $"relay stream {Stream.Id}: '{Stream.Hello.ServerName}', map {Stream.Header.MapName} ({Stream.Header.Gametype}), "
                     + (Stream.Ended ? (Viewers.Drained ? "ended" : "ended (playing delayed ending)") : Stream.Connected ? "receiving" : "link down");
        yield return $"  delay {Stream.Config.DelaySeconds:0.#} s (effective {Viewers.Clock.EffectiveDelay(Stream.Buffer.NewestServerTime):0.#} s), "
                     + $"chat {(Stream.Config.Chat == RelayChatPolicy.SpectatorsToPlayers ? "to players" : "relay only")}";
        yield return $"  buffer {Stream.Buffer.Count} frames, {Stream.Buffer.RetainedBytes / (1024 * 1024)} MiB, "
                     + $"{Stream.Buffer.NewestServerTime - Stream.Buffer.EarliestServerTime:0} s; {Viewers.DetachedCount} viewer(s) rewound/paused";
        if (Stream.Recorder is { } rec)
            yield return rec.Fault is { } fault
                ? $"  recording failed: {rec.Path}: {fault.Message}"
                : $"  {(rec.Recording ? "recording" : "recorded")} {rec.Path} ({rec.DurationSeconds:0} s)";
    }
}
