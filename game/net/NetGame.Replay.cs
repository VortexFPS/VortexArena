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
    private VortexArena.Net.Demo.DemoPlayback? _demoPlayback;   // active replay source on ServerNet.ReplaySource
    private string _replayDemoPath = "";        // non-empty → this listen server boots in replay mode
    private Client.SpectatorCamera? _spectatorCam; // [T65] free-roam replay camera (replaces the predicted eye)

    /// <summary>[T63] One-shot handoff for <c>playdemo</c> across the Shell's listen-server reboot: the reboot
    /// builds a fresh NetGame (via <see cref="MapChangeRequested"/>, which only carries map/gametype/bots), so
    /// the demo path rides this static and is consumed by <see cref="StartListenServer"/> on the new instance.</summary>
    internal static string? PendingReplayDemo;

    /// <summary>This listen server is a demo replay host (entities injected from a recording).</summary>
    private bool IsReplay => !string.IsNullOrEmpty(_replayDemoPath);

    /// <summary>
    /// [T63] Configure this node as a DEMO REPLAY host (planning/specs/demo-replay-and-spectator.md §10): a
    /// listen server booted on the demo's own map whose networked entities are injected from the recording
    /// instead of a live match. The local viewer joins as a free-flying spectator; time control rides the
    /// <c>demo_pause</c>/<c>demo_seek</c>/<c>demo_speed</c> console commands. Returns false (and logs) when the
    /// file is unreadable, so the caller can stay on the menu instead of booting a broken session.
    /// </summary>
    public bool ConfigureReplay(string demoPath, string playerName = "player",
        VirtualFileSystem? vfs = null, VortexArena.Engine.Simulation.CvarService? cvars = null,
        int port = DefaultPort)
    {
        VortexArena.Net.Demo.DemoHeaderInfo header;
        try
        {
            header = VortexArena.Net.Demo.DemoFormat.ReadHeader(demoPath);
        }
        catch (System.Exception ex)
        {
            GD.PrintErr($"[NetGame] cannot replay '{demoPath}': {ex.Message}");
            return false;
        }
        ConfigureListenServer(header.MapName, header.Gametype, botCount: 0, port: port, playerName: playerName,
            serverName: "Vortex Arena Replay", vfs: vfs, cvars: cvars);
        _replayDemoPath = demoPath;
        return true;
    }

    // [T63] Replay drive (the two-clock model, spec §3): advance the demo playhead by real time × speed
    // BEFORE the server tick so BuildEntitySet injects the fresh recorded set (the sim/snapshot clock keeps
    // running at real time — pause freezes the entities, not the stream). [T76] The crossed event packets are
    // NOT sent from here any more: ServerNet.FlushReplayEvents drains them inside the encode, after the snapshot
    // that carries their entity state, so a viewer gets them in live order. Replay hosts are single-threaded
    // (StartListenServer), so this, the copy and the drain all run on the main thread in that order.
    private void DriveReplay(float dt)
    {
        if (_demoPlayback is null || _server is null)
            return;
        using (VortexArena.Common.Diagnostics.Prof.Sample("replay.drive"))
            _demoPlayback.Advance(dt);
    }

    /// <summary>[T76] The factor the client's visual clocks run at on top of slowmo: the playhead's
    /// <see cref="VortexArena.Net.Demo.DemoPlayback.VisualTimeScale"/> in a replay (pause freezes smoke and legs,
    /// slow motion slows them, rewind freezes them), 1 everywhere else.</summary>
    private float ReplayVisualTimeScale() => _demoPlayback?.VisualTimeScale ?? 1f;

    /// <summary>[T76] DemoEventIndex mirrors three NetControl bytes (the enum lives in this assembly, which the
    /// pure library cannot reference). Checked when a replay opens so a renumbering fails loudly instead of
    /// silently leaving sound loops keyed to the wrong entities.</summary>
    private static bool DemoEventControlBytesMatch()
        => VortexArena.Net.Demo.DemoEventIndex.ControlEventBundle == (byte)NetControl.EventBundle
           && VortexArena.Net.Demo.DemoEventIndex.ControlReliableBundle == (byte)NetControl.ReliableBundle
           && VortexArena.Net.Demo.DemoEventIndex.ControlSoundBundle == (byte)NetControl.SoundBundle;

    /// <summary>[T76] Parse a demo time/speed console argument, refusing NaN/∞ (and junk, which ArgFloat would
    /// read as 0) so a typo cannot freeze the playhead.</summary>
    private static bool TryParseDemoNumber(string arg, out double value)
        => double.TryParse(arg, System.Globalization.NumberStyles.Float,
               System.Globalization.CultureInfo.InvariantCulture, out value)
           && double.IsFinite(value);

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

        if (IsReplay)
        {
            try
            {
                var playback = VortexArena.Net.Demo.DemoPlayback.OpenFile(_replayDemoPath);
                if (playback.Header.BuildParity != NetProtocol.BuildParity())
                {
                    GD.PrintErr($"[NetGame] demo '{_replayDemoPath}' was recorded by an incompatible build — refusing to misrender it.");
                    playback.Dispose();
                    _replayDemoPath = "";
                }
                else
                {
                    if (!DemoEventControlBytesMatch())
                        GD.PrintErr("[NetGame] DemoEventIndex control bytes no longer match NetControl — replayed sound loops will not follow their entities. Update DemoEventIndex.");
                    playback.Log = msg => GD.Print(msg);
                    _demoPlayback = playback;
                    _server.ReplaySource = playback;
                    GD.Print($"[NetGame] replaying demo '{_replayDemoPath}' "
                             + $"(map '{playback.Header.MapName}', {playback.DurationSeconds:0.0}s, "
                             + $"{playback.Header.Roster.Count} recorded players).");
                }
            }
            catch (System.Exception ex)
            {
                GD.PrintErr($"[NetGame] could not open demo '{_replayDemoPath}': {ex.Message}");
                _replayDemoPath = "";
            }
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
            if (_demoRecorder is not null && _server is not null)
                _demoRecorder.AddRosterEntry(RosterEntryFor(p));
        };

        // GameWorld.Boot already ran this map's OnMatchStart (map-init happens inside Boot, BEFORE these hooks
        // exist), so an sv_autodemo match is flagged Recording with no writer attached — catch up now.
        if (_serverWorld.Demo.Recording && _demoRecorder is null && !IsReplay)
            StartDemoRecording(_serverWorld.Demo.CurrentDemoName);

        cmd.Register("record", "record <filename> — record a server-side demo to demos/<filename>.xgd", ctx =>
        {
            if (_demoPlayback is not null) { ctx.Print("cannot record while playing back a demo"); return true; }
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
            if (_demoRecorder is null) { ctx.Print("not recording a demo"); return true; }
            string path = _demoRecorder.Path;
            float duration = _demoRecorder.DurationSeconds;
            StopDemoRecording();
            ctx.Print($"completed demo: {path} ({duration:0.0}s)");
            return true;
        });

        cmd.Register("playdemo", "playdemo <filename> — play back a recorded demo (.xgd)", ctx =>
        {
            string arg = ctx.Arg(1);
            if (string.IsNullOrWhiteSpace(arg)) { ctx.Print("usage: playdemo <filename>"); return true; }
            string path = ResolveDemoPath(arg);
            VortexArena.Net.Demo.DemoHeaderInfo header;
            try { header = VortexArena.Net.Demo.DemoFormat.ReadHeader(path); }
            catch (System.Exception ex) { ctx.Print($"cannot play '{arg}': {ex.Message}"); return true; }
            if (header.BuildParity != NetProtocol.BuildParity())
            {
                ctx.Print($"demo '{arg}' was recorded by an incompatible build");
                return true;
            }
            // A replay boots as a fresh listen server on the DEMO's map; the path rides the one-shot static
            // across the Shell reboot (RequestMapChange tears this NetGame down and builds the next).
            PendingReplayDemo = path;
            ctx.Print($"playing demo {path} (map '{header.MapName}', {header.DurationSeconds:0.0}s)");
            RequestMapChange(header.MapName);
            return true;
        });

        cmd.Register("demo_pause", "demo_pause — toggle demo playback pause", ctx =>
        {
            if (_demoPlayback is null) { ctx.Print("not playing a demo"); return true; }
            _demoPlayback.Paused = !_demoPlayback.Paused;
            ctx.Print(_demoPlayback.Paused ? "demo paused" : "demo resumed");
            return true;
        });

        cmd.Register("demo_seek", "demo_seek <seconds> — seek demo playback to an absolute time", ctx =>
        {
            if (_demoPlayback is null) { ctx.Print("not playing a demo"); return true; }
            if (!TryParseDemoNumber(ctx.Arg(1), out double seconds))
            {
                ctx.Print($"usage: demo_seek <seconds> (demo at {_demoPlayback.PlayheadSeconds:0.0}s / {_demoPlayback.DurationSeconds:0.0}s)");
                return true;
            }
            _demoPlayback.Seek(seconds);
            ctx.Print($"demo at {_demoPlayback.PlayheadSeconds:0.0}s / {_demoPlayback.DurationSeconds:0.0}s");
            return true;
        });

        cmd.Register("demo_speed", "demo_speed <factor> — set demo playback speed (0.25×–4×; negative rewinds)", ctx =>
        {
            if (_demoPlayback is null) { ctx.Print("not playing a demo"); return true; }
            // [T76] Negative = smooth rewind (it was only reachable from the control bar's R key). 0, NaN and ∞
            // print the current speed instead of reaching the playhead.
            if (!TryParseDemoNumber(ctx.Arg(1), out double factor) || factor == 0.0)
            {
                ctx.Print($"demo speed is {_demoPlayback.Speed:0.##}×");
                return true;
            }
            _demoPlayback.Speed = (float)factor;
            ctx.Print($"demo speed {_demoPlayback.Speed:0.##}×");
            return true;
        });
    }

    /// <summary>Start recording the live match to <c>demos/&lt;name&gt;.xgd</c>: build the header (map/gametype/
    /// build-parity/roster) and attach a <see cref="VortexArena.Net.Demo.DemoRecorder"/> as the server's
    /// <see cref="ServerNet.DemoSink"/>. Also the <see cref="DemoControl.StartRecording"/> action.</summary>
    private void StartDemoRecording(string name)
    {
        if (_serverWorld is null || _server is null || _demoRecorder is not null || _demoPlayback is not null)
            return;
        try
        {
            string path = ResolveDemoPath(name);
            var header = new VortexArena.Net.Demo.DemoHeaderInfo
            {
                BuildParity = NetProtocol.BuildParity(),
                TickRate = 1f / VortexArena.Engine.Simulation.SimulationLoop.TicRate,
                MapName = _map,
                Gametype = _gametype,
                StartWallclockUnixMs = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            foreach (Player p in _serverWorld.Clients.Players)
                if (!p.IsObserver)
                    header.Roster.Add(RosterEntryFor(p));
            // demo_keyframe_interval (spec §4: ticks, default 144 ≈ 2s @ 72Hz) tunes file size vs seek latency;
            // the recorder takes seconds, so convert via the sim tick PERIOD.
            float intervalTicks = _serverWorld.Services.Cvars.GetFloat("demo_keyframe_interval");
            float intervalSeconds = intervalTicks > 0f
                ? intervalTicks * VortexArena.Engine.Simulation.SimulationLoop.TicRate
                : VortexArena.Net.Demo.DemoRecorder.DefaultKeyframeIntervalSeconds;
            _demoRecorder = VortexArena.Net.Demo.DemoRecorder.CreateFile(path, header, intervalSeconds);
            _server.DemoSink = _demoRecorder;
            GD.Print($"[NetGame] demo recording started: {path}");
        }
        catch (System.Exception ex)
        {
            GD.PrintErr($"[NetGame] could not start demo recording '{name}': {ex.Message}");
            _demoRecorder?.Dispose();
            _demoRecorder = null;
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
        if (_demoRecorder is null)
            return;
        if (_server is not null)
            _server.DemoSink = null;
        GD.Print($"[NetGame] demo recording finished: {_demoRecorder.Path} "
                 + $"({_demoRecorder.DurationSeconds:0.0}s, {_demoRecorder.FrameCount} frames)");
        _demoRecorder.Stop();
        _demoRecorder = null;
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

    /// <summary>[T65] The spectator camera's follow-target feed: every recorded player currently in the client's
    /// decoded entity stream, at its interpolated pose (the same source the renderer draws from).</summary>
    private System.Collections.Generic.List<Client.SpectatorCamera.FollowTarget> CollectSpectatorTargets()
    {
        var targets = new System.Collections.Generic.List<Client.SpectatorCamera.FollowTarget>();
        if (_client is null)
            return targets;
        foreach (int id in _client.RemoteIds)
        {
            if (!_client.TryGetRemoteState(id, out NetEntityState s) || s.Kind != NetEntityKind.Player)
                continue;
            if (!_client.SampleRemote(id, _client.LatestServerTime, out NVec3 origin, out _))
                origin = s.Origin;
            targets.Add(new Client.SpectatorCamera.FollowTarget(id, origin));
        }
        return targets;
    }
}
