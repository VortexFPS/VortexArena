using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Formats.Vfs;
using VortexArena.Formats.Vmap;
using VortexArena.Common;            // GameInit
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;   // Player (LocalServerPlayer)
using VortexArena.Common.Math;
using VortexArena.Common.Menu;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;
using VortexArena.Engine.Collision;
using VortexArena.Engine.Console;
using VortexArena.Game.Loaders;
using VortexArena.Game.Client;
using VortexArena.Game.Console;
using VortexArena.Game.Hud;
using VortexArena.Game.Menu;
using VortexArena.Modding;
using VortexArena.Net;
using VortexArena.Net.Replay;
using VortexArena.Server;
using EngineServices = VortexArena.Engine.Simulation.EngineServices;
using GVec3 = Godot.Vector3;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

// Demo record/replay (T62/T63/T65): the NetGame side of planning/specs/demo-replay-and-spectator.md, kept in
// its own partial so the demo work does not interleave with the rest of NetGame.cs (which merges from main often).
public sealed partial class NetGame : Node3D
{
    // --- demo record/replay (T62/T63/T65, planning/specs/demo-replay-and-spectator.md) ---
    private VortexArena.Net.Demo.DemoRecorder? _demoRecorder;   // active `record` sink on ServerNet.DemoSink
    private VortexArena.Net.AntiCheat.VxacTelemetryWriter? _vxacTelemetry; // optional .vxac.gz telemetry sidecar
    private VortexArena.Net.Demo.DemoPlayback? _demoPlayback;   // active replay source on ServerNet.ReplaySource
    private string _replayDemoPath = "";        // non-empty → this listen server boots in replay mode
    private Client.SpectatorCamera? _spectatorCam; // [T65] free-roam replay camera (replaces the predicted eye; T77 host-driven)

    // [T76] Replay time control: the demo_at triggers (playhead clock), the replay-only key layer the control bar
    // consults (demo_bind), and the viewer-side discontinuity applier (dedupes markers by generation).
    private readonly ReplayTriggerSchedule _replayTriggers = new();
    private readonly List<string> _replayTriggerFire = new();
    private ReplayTriggerDriver? _replayTriggerDriver;
    private readonly ReplayKeyLayer _replayKeys =
        new(name => VortexArena.Game.Console.BindInput.TranslateEngineKey(name));
    private readonly ReplayPresentationReset _replayPresentation = new();

    // [T65] When the client's visual random streams are reseeded (VisualSeed): replay open, every applied
    // discontinuity, the capture's seek; back to entropy when the replay ends.
    private readonly VortexArena.Net.Capture.ReplayVisualSeeding _visualSeeding =
        new(VortexArena.Common.Presentation.VisualRandom.Current);
    private ReplayPresentationSink? _replayPresentationSink;

    // The same validated reader survives the deferred reboot. Never tear down a session on
    // the strength of a header alone, or reopen a different file after approving the first.
    internal sealed record PreparedReplay(string Path, VortexArena.Net.Demo.DemoPlayback Playback);

    /// <summary>This listen server is a demo replay host (entities injected from a recording).</summary>
    internal bool IsReplay => !string.IsNullOrEmpty(_replayDemoPath) || _relayHost is not null; // [T80] a relay host replays its stream

    internal static PreparedReplay? PrepareReplay(string path, out string? error)
    {
        VortexArena.Net.Demo.DemoPlayback? playback = null;
        try
        {
            playback = VortexArena.Net.Demo.DemoPlayback.OpenFile(path);
            ValidateReplayHeader(playback.Header);
            error = null;
            return new PreparedReplay(path, playback);
        }
        catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException
                                    or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            playback?.Dispose();
            error = ex.Message;
            return null;
        }
    }

    internal void ConfigureReplay(PreparedReplay replay, string playerName, VirtualFileSystem? vfs,
        VortexArena.Engine.Simulation.CvarService? cvars, int port, AssetLoader? sharedAssets = null)
    {
        var header = replay.Playback.Header;
        ConfigureListenServer(header.MapName, header.Gametype, botCount: 0, port: port, playerName: playerName,
            serverName: "Vortex Arena Replay", vfs: vfs, cvars: cvars, sharedAssets: sharedAssets);
        _replayDemoPath = replay.Path;
        _demoPlayback = replay.Playback;
    }

    internal static void ValidateReplayHeader(VortexArena.Net.Demo.DemoHeaderInfo header)
    {
        // A cold --playdemo runs before the first world boot. BuildParity includes the effects
        // and notifications catalogs; comparing their empty hashes would reject valid demos.
        VortexArena.Common.GameInit.PrewarmCatalogs();
        if (header.BuildParity != NetProtocol.BuildParity())
            throw new System.IO.InvalidDataException("demo was recorded by an incompatible build");
        if (string.IsNullOrWhiteSpace(header.MapName) || string.IsNullOrWhiteSpace(header.Gametype))
            throw new System.IO.InvalidDataException("demo has no map or gametype");
    }

    // [T63] Replay drive (the two-clock model, spec §3): advance the demo playhead by real time × speed
    // BEFORE the server tick so BuildEntitySet injects the fresh recorded set (the sim/snapshot clock keeps
    // running at real time — pause freezes the entities, not the stream). [T76] The crossed event packets are
    // NOT sent from here any more: ServerNet.FlushReplayEvents drains them inside the encode, after the snapshot
    // that carries their entity state, so a viewer gets them in live order. Replay hosts are single-threaded
    // (StartListenServer), so this, the copy and the drain all run on the main thread in that order.
    private void DriveReplay(float dt)
    {
        DriveRelayHost(dt); // [T80] a relay host's live playhead and DVR viewers (NetGame.Relay.cs)
        if (_demoPlayback is null || _server is null)
            return;
        using (VortexArena.Common.Diagnostics.Prof.Sample("replay.drive"))
        {
            _demoPlayback.RebuildWindowSeconds = SeekRebuildWindow();
            _demoPlayback.ChatRebuildSeconds = ChatPanel.CurrentRebuildWindow;
            if (!DriveCapture()) // [T65] a render child steps the playhead by exact frames instead (NetGame.Capture.cs)
                _demoPlayback.Advance(dt);
            RunReplayTriggers();
        }
        SyncReplayFollow();
    }

    // [T78 recorder gaps] The follow target last reported to the replay host (-1 = never sent), to which client, and
    // the server time it was sent at.
    private int _replayFollowSent = -1;
    private ClientNet? _replayFollowClient;
    private float _replayFollowSentAt;

    /// <summary>[T78 recorder gaps] Server seconds after a follow change before the HUD trusts the owner block to carry
    /// the new player's recorded HUD: the reliable report and the next snapshot back, a few ticks on loopback. Until
    /// then the panels keep the previous binding instead of flashing the observer's own (empty) stats.</summary>
    private const float ReplayFollowSettleSeconds = 0.05f;

    /// <summary>
    /// [T78 recorder gaps] A local replay's spectator camera owns the follow (F, <c>camera_follow</c>): report each change
    /// to the replay host, which then sends the followed player's recorded HUD in our owner block (health, armor, ammo,
    /// weapons, keys — what a live spectator sees). Sent as owned, so the host leaves the choice alone on +attack and
    /// keeps our spectatee field at "observing" (the spectator camera stays a free observer for every other gate).
    /// </summary>
    private void SyncReplayFollow()
    {
        if (_spectatorCam is null || _cameraHost is null || _client is not { Accepted: true } client)
            return;
        if (!ReferenceEquals(client, _replayFollowClient))
        {
            _replayFollowClient = client; // a new connection knows nothing of an earlier report
            _replayFollowSent = -1;
        }
        int followed = _cameraHost.Core.FollowedId;
        if (followed == _replayFollowSent)
            return;
        _replayFollowSent = followed;
        _replayFollowSentAt = client.LatestServerTime;
        client.SendReplayFollow(followed, owned: true);
    }

    /// <summary>
    /// [T78 recorder gaps] The recorded player whose HUD our owner block carries in a LOCAL replay, or 0. A local replay is
    /// a listen host, whose HUD normally reads the replay world's own observer Player (<see cref="LocalServerPlayer"/>),
    /// and nothing copies a recorded HUD onto that Player (a replay world runs no SpectateCopy). While the spectator
    /// camera follows someone the HUD binds to the networked-stats mirror instead, which reads the owner block, exactly
    /// as on a pure client spectating live (UpdateHudMirror / UpdateFullHudPlayer).
    /// </summary>
    private int LocalReplayHudFollowId
        => _demoPlayback is not null && _replayFollowSent > 0 && _client is { } c
           && ReferenceEquals(c, _replayFollowClient) && _cameraHost?.Core.FollowedId == _replayFollowSent
           && c.LatestServerTime - _replayFollowSentAt >= ReplayFollowSettleSeconds
            ? _replayFollowSent
            : 0;

    /// <summary>[T76] <c>demo_seek_rebuild_window</c> (seconds of recorded notifications a seek re-applies), read
    /// live from the replay host's cvars so it can be tuned mid-replay.</summary>
    private double SeekRebuildWindow()
    {
        var cvars = _serverWorld?.Services.Cvars;
        if (cvars is not null && cvars.Has("demo_seek_rebuild_window"))
        {
            float v = cvars.GetFloat("demo_seek_rebuild_window");
            if (float.IsFinite(v) && v >= 0f)
                return v;
        }
        // A relay has no panel of its own. Keep at least the shipped HUD's hold + fade
        // so a short local preference cannot shorten a remote spectator's history.
        return Math.Max(VortexArena.Net.Demo.DemoPlayback.DefaultRebuildWindow, _fullHud?.Notify?.VisibleSeconds ?? 0.0);
    }

    /// <summary>
    /// [T76] Fire the <c>demo_at</c> triggers the playhead crossed this frame, on the PLAYHEAD clock (paused = no
    /// triggers, 0.5× = half as fast, a seek re-arms rather than fires). A trigger's command runs through the
    /// console after the schedule update, so a command that seeks (a loop: <c>demo_at 30 "demo_seek 10"</c>) is seen
    /// as a jump on the next frame instead of re-entering the schedule mid-walk.
    /// </summary>
    private void RunReplayTriggers()
    {
        // [T65] Not in a capture render child: the capture owns the playhead, and a cfg's demo_at could seek it or
        // run `capture run` (a second runner, then a second render child).
        if (_replayTriggerDriver is null || VideoCaptureHook.Active)
            return;
        _replayTriggerFire.Clear();
        // The driver measures a jump from its TARGET, not from the already-advanced playhead (a trigger at the
        // seek target fires on this frame) — see ReplayTriggerDriver.
        _replayTriggerDriver.Poll(_replayTriggerFire);
        for (int i = 0; i < _replayTriggerFire.Count; i++)
            RunCommand?.Invoke(_replayTriggerFire[i]);
    }

    // =====================================================================================
    //  [T76] Viewer side: discontinuity markers → ClearTransients / camera cut / silent rebuild
    // =====================================================================================

    /// <summary>
    /// [T76] A replay-discontinuity marker arrived (spec §7). Design: the marker is NETWORKED — the replay host queues
    /// it into the recorded event stream and every viewer receives it like any other reliable event — rather than
    /// the host poking the in-process ClientWorld directly. The listen-server viewer of a local replay is in-process
    /// today, but a relay viewer (T80) is not, and the same code path must serve both; the marker's generation
    /// number lets a viewer drop a duplicate. Subscribed for every session, but ClientNet only lets a marker through
    /// when this process hosts the replay (ReplayDiscontinuityPolicy.ViewerAcceptsMarkers): otherwise any live-play
    /// server could blank a player's effects and HUD every tick. The relay DVR (T80) adds the server-announced
    /// replay flag that opens the gate for remote viewers.
    /// </summary>
    private void OnReplayDiscontinuity(ReplayDiscontinuityMarker marker)
    {
        _replayPresentationSink ??= new ReplayPresentationSink(this);
        // [T65] Reseed after the clear: what spawns from here on is a function of the demo and the new instant.
        // Only when this process hosts the replay (a relay viewer has no demo header to seed from).
        if (_replayPresentation.Apply(marker, _replayPresentationSink) && _demoPlayback is not null)
        {
            _visualSeeding.Enabled = DemoVisualSeedEnabled();
            _visualSeeding.Discontinuity(marker.Discontinuity);
            VortexArena.Game.Client.DeterministicParticles.ResetAtDiscontinuity(); // [T65] scene particles restart from here (capture only)
            VortexArena.Game.Client.DeterministicShaders.SweepAtDiscontinuity(GetTree()); // [T65] late-assigned materials onto the capture clock (capture only)
        }
    }

    /// <summary>[T65] <c>demo_visual_seed</c> (default on), read live from the replay host's cvars.</summary>
    private bool DemoVisualSeedEnabled()
    {
        var cvars = _serverWorld?.Services.Cvars;
        return cvars is null || !cvars.Has("demo_visual_seed") || cvars.GetFloat("demo_visual_seed") != 0f;
    }

    /// <summary>[T65] A replay opened: seed the visual streams from its header (first playback is repeatable too).</summary>
    private void BeginReplayVisuals(VortexArena.Net.Demo.DemoPlayback playback)
    {
        _visualSeeding.Enabled = DemoVisualSeedEnabled();
        _visualSeeding.BeginReplay(playback.Header);
    }

    /// <summary>[T65] The replay is going away: live play draws from entropy again.</summary>
    private void EndReplayVisuals()
    {
        if (_visualSeeding.DemoSeed is not null)
            _visualSeeding.EndReplay();
    }

    /// <summary>[T76] Route a notification that a discontinuity marker is re-applying: shown backdated by its age,
    /// with the announcer silenced. Returns false for a live notification (the caller handles it as before).</summary>
    private bool RouteReplayRebuildNotification(in ClientNet.NotificationEvent e)
    {
        if (!e.IsRebuild)
            return false;
        _notifications?.OnNotificationRebuild(e.Notification, e.Type, e.Text, e.StringArgs, e.FloatArgs, e.RebuildAge);
        return true;
    }

    /// <summary>The Godot client's <see cref="IReplayPresentationSink"/>: the one place that knows which client
    /// systems hold transients. Each target is null-checked because a marker can arrive while the HUD/render tree is
    /// still being built (a viewer joining a relay mid-seek).</summary>
    private sealed class ReplayPresentationSink : IReplayPresentationSink
    {
        private readonly NetGame _g;

        public ReplayPresentationSink(NetGame game) => _g = game;

        public void ClearTransients(ReplayDiscontinuityKind kind)
        {
            if (_g._render is { } render && GodotObject.IsInstanceValid(render))
                render.ClearTransients();
            _g._notifications?.ClearTransients();
            if (_g._damageText is { } dt && GodotObject.IsInstanceValid(dt))
                dt.Clear();
            // The other HUD feeds with a per-instant lifetime: the recorded chat lines (con_chattime), the pickup
            // slot, the crosshair hit/pickup pulses and the damage red-flash. [T78] Only RECORDED chat is cleared —
            // the rebuild window brings back the lines of the last seconds before the new playhead — and the replay
            // session's own prints (someone typing in the replay, join notices) stay.
            if (_g._fullHud is { } hud && GodotObject.IsInstanceValid(hud))
            {
                hud.GetPanel<ChatPanel>()?.ClearRecorded();
                hud.GetPanel<PickupPanel>()?.Clear();
                hud.Crosshair?.ClearTransients();
            }
            if (_g._viewEffects is { } fx && GodotObject.IsInstanceValid(fx))
                fx.ClearDamageFlash();
            // [T65] Per-entity animation state and choices drawn from the visual streams (see each ClearTransients).
            if (_g._entityView is { } view && GodotObject.IsInstanceValid(view))
                view.ClearTransients();
            if (_g._musicPlayer is { } music && GodotObject.IsInstanceValid(music))
                music.ClearTransients();
            _g._prevHealth = -1; // a seek's health change is not a pain edge (it would re-flash the screen)
        }

        public void CameraCut()
        {
            // [T76/T77 boundary] The camera host owns the replay camera's FreeFly/Follow now. Tell it the timeline
            // jumped (one way: the director decides whether that is a cut, e.g. Follow re-acquires its target at the
            // new instant with a cut and holds the snap for FollowDirector.CutHoldSeconds). Nothing on the camera
            // side calls back into ClearTransients.
            if (_g._cameraHost is { } host && GodotObject.IsInstanceValid(host))
                host.TimelineDiscontinuity();
        }

        public void RebuildPacket(byte[] packet, float ageSeconds) => _g._client?.ApplyReplayRebuildPacket(packet, ageSeconds);

        public void RebuildFinished(in ReplayDiscontinuity discontinuity)
        {
            // [T78] Nothing left to do here: the looping sounds active at the new playhead arrived as the marker's
            // last rebuild record (a SoundBundle of loop records from the v3 loop-sound index, or the keepalive-window
            // fold for a v2 demo — DemoPlayback.CollectLoopRebuild) and ClientNet.ApplyReplayRebuildPacket restarted
            // them through the ordinary loop path. Each loop's keepalive clock starts there and ages at the playhead's
            // pace (ClientRenderTime.LoopKeepaliveScale), so a paused frame after a seek stays audible for as long as
            // the pause lasts; forward play's recorded keepalives take over within a tick of resuming.
        }
    }

    /// <summary>[T78] A recorded chat line from the replay (forward play, or a seek's rebuild backdated by its age):
    /// into the chat panel tagged as recorded so the next seek can clear exactly these lines, and, on forward play
    /// only, into the console like any print (a rebuild must not print the same lines again).</summary>
    private void OnReplayChat(string line, float ageSeconds, bool rebuild)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        _fullHud?.GetPanel<ChatPanel>()?.AddLine(line, ageSeconds, recorded: true);
        if (!rebuild)
            ConsolePrint?.Invoke(line);
    }

    /// <summary>[T78] The recorded VIEW angles of a replayed player at <paramref name="renderTime"/> on the client's
    /// entity render clock (format v3), for the camera core's <c>EntityPose.ViewAngles</c>. The replay is a listen
    /// server, so that clock is the replay world's snapshot clock DemoPlayback stamps its angle history with. False
    /// outside a replay, for non-players and for v2 demos.</summary>
    internal bool TryGetReplayViewAngles(int netId, float renderTime, out NVec3 viewAngles)
    {
        viewAngles = default;
        return _demoPlayback is { } pb && pb.TryGetViewAngles(netId, renderTime, out viewAngles);
    }

    /// <summary>[T76] The factor the client's visual clocks run at on top of slowmo: the playhead's
    /// <see cref="VortexArena.Net.Demo.DemoPlayback.VisualTimeScale"/> in a replay (pause freezes smoke and legs,
    /// slow motion slows them, rewind freezes them), 1 everywhere else.</summary>
    private float ReplayVisualTimeScale()
        => _demoPlayback?.VisualTimeScale ?? _client?.RelayTimeline?.PresentationScale ?? 1f;

    /// <summary>[T76] DemoEventIndex mirrors three NetControl bytes (the enum lives in this assembly, which the
    /// pure library cannot reference). Checked when a replay opens so a renumbering fails loudly instead of
    /// silently leaving sound loops keyed to the wrong entities.</summary>
    private static bool DemoEventControlBytesMatch()
        => VortexArena.Net.Demo.DemoEventIndex.ControlEventBundle == (byte)NetControl.EventBundle
           && VortexArena.Net.Demo.DemoEventIndex.ControlReliableBundle == (byte)NetControl.ReliableBundle
           && VortexArena.Net.Demo.DemoEventIndex.ControlSoundBundle == (byte)NetControl.SoundBundle
           && VortexArena.Net.Demo.DemoEventIndex.ControlServerPrint == (byte)NetControl.ServerPrint
           && VortexArena.Net.Demo.DemoEventIndex.ControlFireballBlast == (byte)NetControl.FireballBlast
           && VortexArena.Net.Demo.DemoEventIndex.ControlReplayChat == (byte)NetControl.ReplayChat
           && VortexArena.Net.Demo.DemoStateIndex.ControlMatchState == (byte)NetControl.MatchState
           && VortexArena.Net.Demo.DemoStateIndex.ControlRadarLinks == (byte)NetControl.RadarLinks
           && ReplayDiscontinuityWire.ControlReplayDiscontinuity == (byte)NetControl.ReplayDiscontinuity
           && VortexArena.Net.Demo.DemoLiveState.ControlWaypoints == (byte)NetControl.Waypoints // [T78 recorder gaps]
           && VortexArena.Net.Demo.DemoLiveState.ControlItemsTime == (byte)NetControl.ItemsTime
           && VortexArena.Net.Demo.DemoLiveState.ControlMapVote == (byte)NetControl.MapVote
           && VortexArena.Net.ModeHud.Control == (byte)NetControl.ModeHud
           && ReplayFollowWire.ControlReplayFollow == (byte)NetControl.ReplayFollow;

    // =====================================================================================
    //  Demo record/replay wiring (T62/T63 — planning/specs/demo-replay-and-spectator.md)
    // =====================================================================================

    /// <summary>
    /// Attach the demo seams to the freshly-booted listen server: in replay mode open the demo and install it
    /// as <see cref="ServerNet.ReplaySource"/> (build-parity gated — an incompatible demo is rejected with an
    /// honest message, never misrendered); wire <see cref="DemoControl"/>'s start/stop actions to the real
    /// recorder (the <c>sv_autodemo</c> match-boundary lifecycle); and register the demo console commands.
    /// </summary>
    private void SetupDemoHooks(Commands cmd)
    {
        if (_serverWorld is null || _server is null)
            return;

        if (!SetupRelayHost() && _demoPlayback is not null)
        {
            if (!DemoEventControlBytesMatch())
                GD.PrintErr("[NetGame] DemoEventIndex control bytes no longer match NetControl — replayed sound loops will not follow their entities. Update DemoEventIndex.");
            _demoPlayback.Log = msg => GD.Print(msg);
            _demoPlayback.RebuildWindowSeconds = SeekRebuildWindow();
            _demoPlayback.ChatRebuildSeconds = ChatPanel.CurrentRebuildWindow;
            BeginReplayVisuals(_demoPlayback); // [T65]
            _replayTriggerDriver = new ReplayTriggerDriver(_replayTriggers, _demoPlayback);
            _server.ReplaySource = _demoPlayback;
            _serverWorld.Clients.WatchOnly = true; // nobody gets a body in a replay world
            GD.Print($"[NetGame] replaying demo '{_replayDemoPath}' "
                     + $"(map '{_demoPlayback.Header.MapName}', {_demoPlayback.DurationSeconds:0.0}s, "
                     + $"{_demoPlayback.Header.Roster.Count} recorded players).");
            ReportReplayLimits(_demoPlayback);
        }

        // DemoControl (QC the sv_autodemo lifecycle) decides WHEN to record at match boundaries; hand it the
        // actual byte recorder it was designed to delegate to (closing that file's "host wires" TODO).
        _serverWorld.Demo.StartRecording = StartDemoRecording;
        _serverWorld.Demo.StopRecording = StopDemoRecording;
        // Roster catch-up: clients (bots included) who connect after recording started — an sv_autodemo
        // recording begins at match start, BEFORE the bots join — are appended to the recorder's roster and
        // serialized as the file's FINAL roster at Finish.
        _serverWorld.Demo.ClientJoined = p =>
        {
            // [T80] through the tap, so the relay uplink's roster grows too (DemoSinkFanOut)
            if (_server?.DemoSink is { } sink)
                sink.AddRosterEntry(RosterEntryFor(p));
        };

        // [T78] Chat into the recording: Chat.Say reports each delivered public/team/spectator message once; the
        // recorder's kind decides what it may keep (DemoChatPolicy — never a private tell).
        _serverWorld.Commands.ChatRecorded = (teamsay, line) => _server?.RecordDemoChat(
            teamsay == 0 ? VortexArena.Net.Demo.DemoChatScope.Public
            : teamsay > 0 ? VortexArena.Net.Demo.DemoChatScope.Team
            : VortexArena.Net.Demo.DemoChatScope.Spectator, line);
        HookRelayHostChat(); // [T80] on a relay host, viewers' lines go up to the players instead (NetGame.Relay.cs)

        // GameWorld.Boot already ran this map's OnMatchStart (map-init happens inside Boot, BEFORE these hooks
        // exist), so an sv_autodemo match is flagged Recording with no writer attached — catch up now.
        if (_serverWorld.Demo.Recording && _demoRecorder is null && !IsReplay)
            StartDemoRecording(_serverWorld.Demo.CurrentDemoName);
        if (_vxacTelemetry is null && !IsReplay && _serverWorld.Services.Cvars.GetFloat("sv_anticheat_telemetry") != 0f)
            StartAntiCheatTelemetry(pairedDemoPath: _demoRecorder?.Path);
        SetupRelayUplink(); // [T80] push the match to sv_relay_uplink (NetGame.Relay.cs)

        cmd.Register("record", "record <filename> — record a server-side demo to demos/<filename>.xgd", ctx =>
        {
            if (IsReplay) { ctx.Print("cannot record while playing back a demo"); return true; } // [T80] a relay records by itself (sv_relay_record)
            if (_demoRecorder is not null) { ctx.Print($"already recording to {_demoRecorder.Path} — `stop` it first"); return true; }
            string name = ctx.Arg(1);
            if (string.IsNullOrWhiteSpace(name)) { ctx.Print("usage: record <filename>"); return true; }
            StartDemoRecording(name);
            ctx.Print(_demoRecorder is not null
                ? $"recording to {_demoRecorder.Path}"
                : "could not start recording (see the log)");
            return true;
        });

        cmd.Register("stop", "stop — finish and save the demo currently being recorded", ctx =>
        {
            if (_demoRecorder is not { } recorder) { ctx.Print("not recording a demo"); return true; }
            StopDemoRecording();
            ctx.Print(recorder.Fault is { } fault
                ? $"could not finish demo {recorder.Path}: {fault.Message}"
                : $"completed demo: {recorder.Path} ({recorder.DurationSeconds:0.0}s)");
            return true;
        });

        cmd.Register("playdemo", "playdemo <filename> — play back a recorded demo (.xgd)", ctx =>
        {
            if (CaptureOwnsPlayhead(ctx, "playdemo")) return true; // [T65] a render child replays its job's demo only
            string arg = ctx.Arg(1);
            if (string.IsNullOrWhiteSpace(arg)) { ctx.Print("usage: playdemo <filename>"); return true; }
            if (_relayHost is not null) { ctx.Print("a relay follows its match stream"); return true; }
            string path = ResolveDemoPath(arg);
            if (PrepareReplay(path, out string? error) is not { } replay)
            {
                ctx.Print($"cannot play '{arg}': {error}");
                return true;
            }
            var header = replay.Playback.Header;
            QueueChange(new LevelChange(header.MapName, header.Gametype, replay));
            ctx.Print($"playing demo {path} (map '{header.MapName}', {header.DurationSeconds:0.0}s)");
            return true;
        });

        RegisterReplayTimeCommands(cmd);
        RegisterRelayViewerCommands(cmd); // [T80] demo_live
        RegisterRelayCommands(cmd);       // [T80] relay_status
        RegisterDemoBookmarkCommands(cmd);
        RegisterCaptureCommands(cmd); // [T65] capture clip/here/bookmark/demo/run (NetGame.Capture.cs)
        RegisterCampathCommands(cmd); // [T75] campath_* camera-path scripting (NetGame.Campath.cs)
    }

    /// <summary>
    /// [T78] Tell the viewer, once, what this demo cannot do and whether its map matches (spec §16 rule 2: an honest
    /// message, never a silent misrender). A v2 demo plays with reduced features; a client demo is PVS-limited.
    /// </summary>
    private void ReportReplayLimits(VortexArena.Net.Demo.DemoPlayback playback)
    {
        VortexArena.Net.Demo.DemoHeaderInfo h = playback.Header;
        if (h.FormatVersion < VortexArena.Net.Demo.DemoFormat.FormatVersion)
            GD.Print($"[NetGame] demo format v{h.FormatVersion}: no scoreboard, timer, view angles, markers or recorded "
                     + "chat (recorded before format v3).");
        if (h.Kind == VortexArena.Net.Demo.DemoKind.Client)
            GD.Print("[NetGame] client demo: only what that player's client received was recorded (PVS-limited).");
        string? local = MapContentHash(h.MapName);
        if (VortexArena.Net.Demo.DemoMarkerNavigation.MapProblem(h.MapName, h.MapHash, local) is { } problem)
            GD.PrintErr($"[NetGame] {problem}.");
    }

    private static readonly Dictionary<string, string> MapHashCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>[T78] Lower-case hex SHA-256 of the mounted map file (<c>.bsp</c>, else <c>.vmap</c>), or null when it
    /// is not mounted. Cached per VFS content stamp (the providing file or pack, its size and mtime —
    /// <see cref="VirtualFileSystem.TryGetContentStamp"/>), checked BEFORE the map is read: sv_autodemo starts a
    /// recording at every match start and a replay hashes on open, and re-reading tens of MB of BSP on the thread that
    /// starts the recording each time would cost a hitch for an answer that has not changed. A mount with no stamp is
    /// read and hashed every time (correct, just not cached).</summary>
    private string? MapContentHash(string map)
    {
        if (_vfs is null || string.IsNullOrEmpty(map))
            return null;
        foreach (string vpath in new[] { $"maps/{map}.bsp", $"maps/{map}.vmap" })
        {
            if (!_vfs.Exists(vpath))
                continue;
            string? stamp = _vfs.TryGetContentStamp(vpath);
            if (stamp is not null)
                lock (MapHashCache)
                    if (MapHashCache.TryGetValue(stamp, out string? cached))
                        return cached;
            byte[] bytes;
            try
            {
                bytes = _vfs.ReadBytes(vpath);
            }
            catch (VortexArena.Formats.AssetParseException)
            {
                return null;
            }
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
            if (stamp is not null)
                lock (MapHashCache)
                    MapHashCache[stamp] = hash;
            return hash;
        }
        return null;
    }

    /// <summary>
    /// [T78] Bookmarks (spec §17): <c>demo_bookmark</c> marks the recording being made (a User marker in the v3
    /// marker trailer); during playback <c>demo_bookmark_next</c>/<c>_prev</c> jump to a mark's window start and
    /// <c>demo_markers</c> lists them. Marks taken DURING playback need the T63 <c>.xgb</c> sidecar and are refused
    /// with a message until it exists.
    /// </summary>
    private void RegisterDemoBookmarkCommands(Commands cmd)
    {
        cmd.Register("demo_bookmark", "demo_bookmark [label] — mark this moment in the demo being recorded (jump to it later with demo_bookmark_next)", ctx =>
        {
            if (_demoPlayback is not null)
            {
                ctx.Print("bookmarks taken during playback need the .xgb sidecar (T63), which is not implemented yet");
                return true;
            }
            if (_demoRecorder is null || _server is null)
            {
                ctx.Print("not recording a demo (sv_autodemo 1 or `record <name>` starts one)");
                return true;
            }
            var cv = _serverWorld?.Services.Cvars;
            if (ctx.Caller is not null && cv is not null && cv.Has("sv_demo_bookmark") && cv.GetFloat("sv_demo_bookmark") == 0f)
            {
                ctx.Print("this server does not accept demo bookmarks (sv_demo_bookmark 0)");
                return true;
            }
            double minInterval = cv is not null && cv.Has("demo_bookmark_min_interval")
                ? Math.Max(0f, cv.GetFloat("demo_bookmark_min_interval")) : 1.0;
            string label = VortexArena.Net.Demo.DemoMarkerClassifier.PlainLabel(ctx.ArgTail(1));
            VortexArena.Net.Demo.DemoMarker? mark = _server.AddDemoBookmark(ctx.Caller, label, minInterval);
            if (mark is { } m && (cv is null || !cv.Has("demo_bookmark_notify") || cv.GetFloat("demo_bookmark_notify") != 0f))
                ctx.Print($"Bookmark {m.Id} — {ReplayCommandParsing.FormatTime(_demoRecorder.DurationSeconds)}"
                          + (m.Label.Length > 0 ? $" ({m.Label})" : ""));
            return true;
        });

        cmd.Register("demo_markers", "demo_markers [all] — list the demo's bookmarks (all: also kills, flag events, rounds)", ctx =>
        {
            if (!ctx.IsServerConsole && _relayHost is null) { ctx.Print("only the host browses this replay's markers"); return true; }
            if (MarkerPlaybackFor(ctx) is not { } pb) { ctx.Print("not playing a demo"); return true; } // [T80] a relay viewer's own
            bool all = string.Equals(ctx.Arg(1), "all", StringComparison.OrdinalIgnoreCase);
            int n = 0;
            foreach (VortexArena.Net.Demo.DemoMarker m in pb.Markers)
            {
                if (!all && m.Source != VortexArena.Net.Demo.DemoMarkerSource.User)
                    continue;
                ctx.Print($"  {m.Id,4}  {ReplayCommandParsing.FormatTime(pb.MarkerSeconds(m))}  {m.Kind,-12} {m.Label}");
                n++;
            }
            ctx.Print(n == 0 ? (pb.Header.FormatVersion < 3 ? "no markers (recorded before demo format v3)" : "no markers")
                             : $"{n} marker(s)");
            return true;
        });

        // [T65] The whole command (capture guard, argument, cvar, jump) is DemoBookmarkJump.RunCommand: the tested path.
        // [T80] It moves the caller's own timeline (the host's replay, or a relay viewer's DVR, never another
        // viewer's) over the markers that caller may browse; the jump is an ordinary seek, so it raises the same Seek
        // discontinuity (transient clear, v3 rebuild, demo_at re-arm, camera cut, visual reseed) as demo_seek.
        foreach ((string name, _, string help) in VortexArena.Net.Demo.DemoBookmarkJump.Commands)
            cmd.Register(name, help, ctx =>
            {
                var cv = _serverWorld?.Services.Cvars;
                VortexArena.Net.Demo.DemoBookmarkJump.RunCommand(name, ctx.Argv, VideoCaptureHook.Active, TimelineFor(ctx, out string? refusal),
                    refusal, MarkerPlaybackFor(ctx), n => cv is not null && cv.Has(n) ? cv.GetFloat(n) : (double?)null, ctx.Print,
                    () => TakeRelayRefusal(ctx));
                return true;
            });
    }

    /// <summary>
    /// [T76] The replay time-control console commands. Every one works through <see cref="IReplayTimeline"/> only, so
    /// they will drive the relay DVR (T80) and the legacy <c>.dem</c> timeline (T81) unchanged, and every one is a
    /// plain command — bindable, aliasable, scriptable with <c>demo_at</c>. Argument parsing lives in
    /// <see cref="ReplayCommandParsing"/> (unit-tested).
    /// </summary>
    private void RegisterReplayTimeCommands(Commands cmd)
    {
        // [T81] The time controls themselves are shared with the legacy .dem playback (ReplayTimelineCommands): the
        // same names, replies and parsing over whichever timeline plays.
        foreach ((string name, string help) in ReplayTimelineCommands.All)
            cmd.Register(name, help, ctx =>
            {
                // [T65] a render child: binds and cfgs must not move the capture's playhead. demo_at/demo_at_clear only
                // edit the trigger list (anything they later run is refused here in turn), as before the merge. The
                // guard and the runner are one tested call (CapturePlayheadGuard.RunTimelineCommand). [T80] Whose
                // timeline: the host's replay, or on a relay the calling viewer's own; demo_at/demo_at_clear run a
                // console line with the host's privilege, so only the host console may schedule one.
                VortexArena.Net.Capture.CapturePlayheadGuard.RunTimelineCommand(VideoCaptureHook.Active, name, ctx.Argv,
                    ctx.ArgTail, TimelineFor(ctx, out string? refusal), refusal, ctx.IsServerConsole, _replayTriggers, ctx.Print,
                    () => TakeRelayRefusal(ctx));
                ReportRelayRefusal(ctx); // a refusal the seek line did not take (demo_pause, demo_speed, …)
                return true;
            });

        cmd.Register("demo_bind", "demo_bind <key> <command…> — bind a key in the replay-only key layer (demo_bind alone lists it)", ctx =>
        {
            if (ctx.ArgCount == 1)
            {
                foreach (KeyValuePair<string, string> kv in _replayKeys.List())
                    ctx.Print($"  {kv.Key,-12} {kv.Value}");
                return true;
            }
            if (ctx.ArgCount < 3)
            {
                string? existing = _replayKeys.Lookup(VortexArena.Game.Console.BindInput.TranslateEngineKey(ctx.Arg(1)) ?? ctx.Arg(1), ctx.Arg(1));
                ctx.Print(existing is null ? $"\"{ctx.Arg(1)}\" is not bound in the replay layer" : $"\"{ctx.Arg(1)}\" = \"{existing}\"");
                return true;
            }
            _replayKeys.Bind(ctx.Arg(1), ctx.ArgTail(2));
            return true;
        });

        cmd.Register("demo_unbind", "demo_unbind <key>|all|defaults — remove a replay-layer key (all: every key; defaults: restore the shipped layer)", ctx =>
        {
            string key = ctx.Arg(1);
            if (string.Equals(key, "all", StringComparison.OrdinalIgnoreCase))
                _replayKeys.UnbindAll();
            else if (string.Equals(key, "defaults", StringComparison.OrdinalIgnoreCase))
                _replayKeys.ResetToDefaults();
            else if (!_replayKeys.Unbind(key))
                ctx.Print($"\"{key}\" is not bound in the replay layer");
            return true;
        });
    }

    /// <summary>Start recording the live match to <c>demos/&lt;name&gt;.xgd</c>: build the header (map/gametype/
    /// build-parity/roster) and attach a <see cref="VortexArena.Net.Demo.DemoRecorder"/> as the server's
    /// <see cref="ServerNet.DemoSink"/>. Also the <see cref="DemoControl.StartRecording"/> action.</summary>
    private void StartDemoRecording(string name)
    {
        if (_serverWorld is null || _server is null || _demoRecorder is not null || IsReplay)
            return;
        try
        {
            string path = ResolveDemoPath(name);
            var header = BuildDemoHeader(VortexArena.Net.Demo.DemoKind.Server, RecordingTiming());
            var recorder = VortexArena.Net.Demo.DemoRecorder.CreateFile(path, header, header.KeyframeIntervalSeconds);
            recorder.Faulted += ex =>
            {
                GD.PrintErr($"[NetGame] demo recording failed: {recorder.Path}: {ex.Message}");
                // A write runs on the tap's owner thread. The current fan-out can finish
                // delivering to the uplink; later broadcasts no longer pay for the failed sink.
                if (ReferenceEquals(_demoRecorder, recorder))
                {
                    _demoRecorder = null;
                    RefreshDemoSink();
                }
            };
            _demoRecorder = recorder;
            RefreshDemoSink(); // [T80] beside the relay uplink, if any
            GD.Print($"[NetGame] demo recording started: {_demoRecorder.Path}");
            if (_vxacTelemetry is null && _serverWorld.Services.Cvars.GetFloat("sv_anticheat_telemetry") != 0f)
                StartAntiCheatTelemetry(pairedDemoPath: _demoRecorder.Path);
        }
        catch (System.Exception ex)
        {
            GD.PrintErr($"[NetGame] could not start demo recording '{name}': {ex.Message}");
            _demoRecorder?.Dispose();
            _demoRecorder = null;
        }
    }

    private VortexArena.Net.Demo.DemoRecordingTiming RecordingTiming()
        => VortexArena.Net.Demo.DemoRecordingTiming.FromTicks(_serverWorld!.Simulation.TickSeconds,
            _serverWorld.Services.Cvars.GetFloat("demo_keyframe_interval"));

    /// <summary>The header of a recording or relay stream, with the same timebase as its encoder.</summary>
    private VortexArena.Net.Demo.DemoHeaderInfo BuildDemoHeader(VortexArena.Net.Demo.DemoKind kind,
        VortexArena.Net.Demo.DemoRecordingTiming timing)
    {
        var header = new VortexArena.Net.Demo.DemoHeaderInfo
        {
            BuildParity = NetProtocol.BuildParity(),
            TickRate = timing.TickRate,
            KeyframeIntervalSeconds = timing.KeyframeIntervalSeconds,
            MapName = _map,
            Gametype = _gametype,
            StartWallclockUnixMs = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Kind = kind,
            RecorderNetId = -1,
            MapHash = MapContentHash(_map) ?? "",
        };
        // Match the connect hook: include observers too. Joining later does not reconnect them.
        // The relay may build this header on the main thread. NetIdForPlayer can allocate an id,
        // so the copy-on-write player list alone is not enough to protect the server's id table.
        if (_simGate is { } gate)
        {
            lock (gate)
                AddRoster();
        }
        else
            AddRoster();
        return header;

        void AddRoster()
        {
            foreach (Player p in _serverWorld!.Clients.PlayersSnapshot)
                header.Roster.Add(RosterEntryFor(p));
        }
    }

    /// <summary>One demo roster entry for a live player — shared by the record-start roster snapshot and the
    /// mid-recording join catch-up so the two can't drift. Colormap mirrors the team code (the same value the
    /// wire's TEAM byte carries; the FFA packed-colors path doesn't reach the demo roster yet).</summary>
    private VortexArena.Net.Demo.DemoRosterEntry RosterEntryFor(Player p)
        => new(_server!.NetIdForPlayer(p), p.NetName, (int)p.Team, p.Model, (int)p.Team);

    /// <summary>Detach + finalize the active demo recording (writes the seek index and patches the header
    /// duration — the file is now self-contained and playable). Also the <see cref="DemoControl.StopRecording"/>
    /// action and part of <see cref="Shutdown"/>, so a quit mid-match still saves the demo.</summary>
    private void StopDemoRecording()
    {
        if (_demoRecorder is not { } recorder)
            return;
        _demoRecorder = null;
        if (_client is not null)
            _client.DemoTap = null;
        _clientDemoTap = null;
        RefreshDemoSink(); // [T80] the relay uplink (if any) keeps streaming
        recorder.Stop();
        if (recorder.Fault is null)
            GD.Print($"[NetGame] demo recording finished: {recorder.Path} "
                     + $"({recorder.DurationSeconds:0.0}s, {recorder.FrameCount} frames)");
        StopAntiCheatTelemetry();
    }

    private void StartAntiCheatTelemetry(string? pairedDemoPath)
    {
        if (_serverWorld is null || _server is null || _vxacTelemetry is not null || IsReplay)
            return;
        try
        {
            long startMs = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string path = !string.IsNullOrEmpty(pairedDemoPath)
                ? System.IO.Path.ChangeExtension(pairedDemoPath, ".vxac.gz")
                : System.IO.Path.Combine(OS.GetUserDataDir(), "telemetry", $"{_map}_{_gametype}_{startMs}.vxac.gz");
            var header = new VortexArena.Net.AntiCheat.VxacHeader(
                BuildParity: NetProtocol.BuildParity(),
                TickRate: 1f / _serverWorld.Simulation.TickSeconds,
                StartUnixMs: startMs,
                MatchId: System.Guid.NewGuid(),
                MapName: _map,
                Gametype: _gametype,
                MapHash: MapContentHash(_map) ?? "",
                Flags: VortexArena.Net.AntiCheat.VxacHeaderFlags.None);
            var writer = VortexArena.Net.AntiCheat.VxacTelemetryWriter.CreateFile(path, in header, compressGzip: true);
            writer.Faulted += ex =>
            {
                GD.PrintErr($"[NetGame] anti-cheat telemetry failed: {writer.Path}: {ex.Message}");
                if (ReferenceEquals(_vxacTelemetry, writer))
                {
                    _vxacTelemetry = null;
                    if (_server is not null) _server.AntiCheatTelemetry = null;
                }
            };
            _vxacTelemetry = writer;
            _server.AntiCheatTelemetry = writer;
            GD.Print($"[NetGame] anti-cheat telemetry started: {writer.Path}");
        }
        catch (System.Exception ex)
        {
            GD.PrintErr($"[NetGame] could not start anti-cheat telemetry: {ex.Message}");
            _vxacTelemetry?.Dispose();
            _vxacTelemetry = null;
            if (_server is not null) _server.AntiCheatTelemetry = null;
        }
    }

    private void StopAntiCheatTelemetry()
    {
        if (_vxacTelemetry is not { } writer)
            return;
        _vxacTelemetry = null;
        if (_server is not null)
            _server.AntiCheatTelemetry = null;
        writer.Stop(finalServerTime: _serverWorld?.Time ?? 0f);
        if (writer.Fault is null)
            GD.Print($"[NetGame] anti-cheat telemetry finished: {writer.Path} "
                     + $"({writer.WrittenRecords} records, {writer.DroppedRecords} dropped)");
        writer.Dispose();
    }

    /// <summary>Resolve a user-typed demo name to a full path: absolute paths pass through; anything else lands
    /// in <c>&lt;user://&gt;/demos/</c> (DemoControl's auto-names already carry a <c>demos/</c> prefix — strip it
    /// so they don't nest); the <c>.xgd</c> extension is appended when missing.</summary>
    internal static string ResolveDemoPath(string name)
    {
        name = name.Trim().Replace('\\', '/');
        if (name.StartsWith("demos/", System.StringComparison.OrdinalIgnoreCase))
            name = name["demos/".Length..];
        if (!name.EndsWith(".xgd", System.StringComparison.OrdinalIgnoreCase))
            name += ".xgd";
        if (System.IO.Path.IsPathRooted(name))
            return name;
        return System.IO.Path.Combine(OS.GetUserDataDir(), "demos", name);
    }

    // [T77] The spectator camera's follow-target feed (CollectSpectatorTargets) is gone: directors read the client's
    // entity table through ClientNetEntitySource/InterpolatedEntitySampler at the render clock (NetGame.Camera.cs).
}
