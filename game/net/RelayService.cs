using System;
using Godot;
using VortexArena.Net;
using VortexArena.Net.Relay;

namespace VortexArena.Game.Net;

/// <summary>
/// [T80 F2] The relay process's receiving side (planning/specs/demo-replay-and-spectator.md §18.1): a node that lives
/// for the whole run, listens on the uplink port, admits the match server (<see cref="RelayIngest"/>), keeps the
/// stream's buffer and recording, and asks the Shell to (re)boot the viewer host whenever a NEW stream starts (the
/// match server changed map, or another match took over). The viewer host itself is an ordinary dedicated
/// <see cref="NetGame"/> in relay mode (<see cref="NetGame.ConfigureRelay"/>), so viewers join it like any server.
///
/// <para>Per frame: poll the uplink socket, hand datagrams to the ingest, ack, time out silent connections. Scoped
/// <c>relay</c> (a top-level node scope in FrameProfiler).</para>
/// </summary>
public sealed partial class RelayService : Node
{
    private RelayEnetListener? _listener;
    private RelayIngest? _ingest;
    private readonly System.Diagnostics.Stopwatch _wall = System.Diagnostics.Stopwatch.StartNew(); // capture-audit: relay host (--relay) pacing: a dedicated process, never a render child
    private RelayHostContext? _current;

    /// <summary>The shared cvar store (MenuState.Cvars): the relay's key and settings.</summary>
    internal Func<VortexArena.Engine.Simulation.CvarService?> Cvars { get; set; } = () => null;

    /// <summary>Called on the main thread when a new stream needs a viewer host (the Shell boots one).</summary>
    internal Action<RelayHostContext>? StreamStarted { get; set; }

    /// <summary>The address allowed to push (<c>--relay &lt;upstream&gt;</c>, else <c>sv_relay_upstream</c>).</summary>
    public string Upstream { get; set; } = "";

    /// <summary>The uplink port (<c>--relay-listen</c>, else <c>sv_relay_listen_port</c>).</summary>
    public int ListenPort { get; set; } = RelayEnetLinkFactory.DefaultUplinkPort;

    /// <summary>The live stream's host context, or null before the first stream.</summary>
    internal RelayHostContext? Current => _current;

    private string Cvar(string name) => Cvars() is { } cv && cv.Has(name) ? cv.GetString(name) : "";

    /// <summary>Open the uplink port. False (logged) when it cannot be bound or the key is unusable.</summary>
    public bool Start()
    {
        if (!RelayAuth.IsUsableKey(Cvar("sv_relay_key")))
            GD.PrintErr($"[relay] sv_relay_key is shorter than {RelayAuth.MinKeyBytes} bytes: every match server will be refused "
                        + "until it is set (the same value as on the match server)");
        _listener = RelayEnetListener.Start(ListenPort);
        if (_listener is null)
            return false;
        // The parity hashes the effect and notification tables, which a match server has filled by the time it
        // pushes; the relay boots no world until a match arrives, so it fills them here first (both are idempotent:
        // every game boot runs them again). Without this the relay hashed empty tables and refused every server.
        VortexArena.Common.Gameplay.Effects.RegisterAll();
        VortexArena.Common.Gameplay.Notifications.RegisterAll();
        _ingest = new RelayIngest(_listener, () => Cvar("sv_relay_key"), NetProtocol.BuildParity())
        {
            Log = msg => GD.Print(msg),
            StreamStarted = OnStreamStarted,
            LinkLost = (s, why) => GD.Print($"[relay] stream {s.Id}: {why}; viewers keep the buffered picture and the stream resumes if the server comes back within {RelayIngest.ResumeWindow:0} s"),
            StreamEnded = s => GD.Print($"[relay] stream {s.Id}: recording finalized; viewers keep the buffered match until a new stream starts"),
            OpenRecorder = OpenRecorder,
            ConfigChanged = OnConfigChanged,
        };
        string upstream = Upstream.Length > 0 ? Upstream : Cvar("sv_relay_upstream");
        if (!string.IsNullOrWhiteSpace(upstream))
        {
            (string host, _) = NetGame.ParseAddress(upstream, 0);
            // An address, not a name: resolve once here (a relay is started with the match server's address known).
            foreach (System.Net.IPAddress ip in ResolveAll(host))
                _ingest.AllowedUpstreams.Add(JoinFailureThrottle.KeyFor(ip.ToString()));
            GD.Print($"[relay] only {upstream} may push a match here");
        }
        _listener.Attach(_ingest, () => _wall.Elapsed.TotalSeconds);
        GD.Print($"[relay] waiting for a match server on UDP {ListenPort}");
        return true;
    }

    private static System.Net.IPAddress[] ResolveAll(string host)
    {
        if (System.Net.IPAddress.TryParse(host, out System.Net.IPAddress? ip))
            return new[] { ip };
        try
        {
            return System.Net.Dns.GetHostAddresses(host);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            GD.PrintErr($"[relay] cannot resolve the upstream '{host}': {ex.Message}; no server will be allowed to push");
            return new[] { System.Net.IPAddress.None };
        }
    }

    public override void _Process(double delta)
    {
        if (_listener is null || _ingest is null)
            return;
        using var _ = VortexArena.Game.Client.FrameProfiler.Scope("relay");
        _listener.Poll();
        _ingest.Pump(_wall.Elapsed.TotalSeconds);
    }

    private void OnStreamStarted(RelayStream stream)
    {
        RelayHostContext? old = _current;
        var clock = new RelayLiveClock { Delay = stream.Config.DelaySeconds };
        var viewers = new RelayViewers(stream.Buffer, clock);
        _current = new RelayHostContext(stream, viewers, _ingest!, Cvars);
        _current.ApplySettings();
        StreamStarted?.Invoke(_current); // the Shell tears the old viewer host down and boots the new one
        old?.Viewers.Dispose();
    }

    private void OnConfigChanged(RelayStream stream)
    {
        if (_current is { } c && ReferenceEquals(c.Stream, stream))
            c.Viewers.Clock.Delay = stream.Config.DelaySeconds;
    }

    private RelayRecorder? OpenRecorder(RelayStream stream)
    {
        if (Cvars() is { } cv && cv.Has("sv_relay_record") && cv.GetFloat("sv_relay_record") == 0f)
            return null;
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture); // capture-audit: relay recording file-name stamp
        string map = string.Concat(stream.Header.MapName.Split(System.IO.Path.GetInvalidFileNameChars()));
        string path = NetGame.ResolveDemoPath($"relay_{stamp}_{map}");
        RelayRecorder recorder = RelayRecorder.CreateFile(path, stream.Header);
        GD.Print($"[relay] recording stream {stream.Id} to {path}");
        return recorder;
    }

    public override void _ExitTree() => Shutdown();

    /// <summary>Finish the recording and close the uplink port (quit).</summary>
    public void Shutdown()
    {
        _ingest?.StopRecording();
        _current?.Viewers.Dispose();
        _current = null;
        _listener?.Dispose();
        _listener = null;
        _ingest = null;
    }
}
