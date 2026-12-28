// Port of Base/darkplaces/cl_main.c CL_Frame (the order of one client frame: clock, input, network
// in, network out, draw), cl_parse.c CL_BeginDownloads and CL_ParseServerInfo (when the old client
// program is unloaded and the new one loaded), cl_input.c CL_Input / CL_SendMove (the cl.movecmd
// history the program predicts from) and CL_UpdateMoveVars (tick rate and time scale from the stats).
using System.Globalization;
using System.Numerics;
using System.Text;
using VortexArena.Common.Config;
using VortexArena.Legacy.Crypto;
using VortexArena.Legacy.Csqc;
using VortexArena.Legacy.Protocol;
using VortexArena.QuakeC;

namespace VortexArena.Legacy;

/// <summary>One frame of player input, as cl_input.c gathers it from the keys (cl.cmd before it is stamped).</summary>
public struct LegacyInput
{
    /// <summary>cl_forwardspeed and friends applied: units per second wished for, signed.</summary>
    public float ForwardMove, SideMove, UpMove;
    /// <summary>Button bits: 1 attack, 2 jump, 4 attack2, 8 zoom, 16 crouch, ...</summary>
    public int Buttons;
    /// <summary>A one-shot command number (weapon switch and the like), 0 for none. It is sent once.</summary>
    public byte Impulse;
}

public sealed class LegacyClientOptions
{
    public DpClientConfig Client { get; } = new();
    /// <summary>Download the server's client program even when the game data has a file of the
    /// announced size and checksum. Off, such a file is used and nothing is downloaded.</summary>
    public bool AlwaysDownloadProgram { get; set; }
    /// <summary>vid.mode.width / height, as CSQC_UpdateView is told.</summary>
    public float ViewWidth { get; set; } = 1024;
    public float ViewHeight { get; set; } = 768;
    /// <summary>cl_movement: whether input commands are marked as predicted (Xonotic's configuration sets it).</summary>
    public bool PredictMovement { get; set; } = true;
    /// <summary>Options for each client program loaded. Null for the defaults. Its
    /// <see cref="CsqcHostOptions.UriRequests"/> (the program's HTTP requests), if any, is the session's
    /// from here on: the session delivers the replies each frame and disposes of it.</summary>
    public CsqcHostOptions? Host { get; set; }
    /// <summary>
    /// DarkPlaces' download cache (cl_parse.c CL_BeginDownloads looks for "dlcache/csprogs.dat.SIZE.CRC"
    /// when the game data's own csprogs.dat is not the one the server names): given the program's name,
    /// size and CRC-16, the cached file's bytes or null. The answer is verified against the size and
    /// CRC again before it is run, so a wrong or tampered cache entry is only a wasted read. Not
    /// consulted when <see cref="AlwaysDownloadProgram"/> is set.
    /// </summary>
    public Func<string, int, int, byte[]?>? ProgramCache { get; set; }
    /// <summary>Called once with a client program that was downloaded and verified (name, size, CRC-16,
    /// bytes): where an owner writes it to its download cache.</summary>
    public Action<string, int, int, byte[]>? ProgramDownloaded { get; set; }
    /// <summary>The package downloads a server may start with "curl" commands (libcurl.c), or null: the
    /// commands are then ignored, and a level whose map the client lacks is entered without it or refused
    /// (<see cref="DpSignonConfig.RequireWorld"/>). The session drives it and disposes of it.</summary>
    public VortexArena.Legacy.Downloads.LegacyPackageDownloads? Packages { get; set; }
}

/// <summary>
/// A whole legacy client without a window: the DarkPlaces connection, the client's clock, the state
/// a client program reads, the program itself (loaded and unloaded as levels come and go) and the
/// input history it predicts from - everything between a socket and a presentation.
///
/// The owner supplies time, datagrams and input, and takes datagrams back:
/// <code>
/// session.Connect(now);
/// each frame:
///     session.BeginFrame(now);
///     foreach datagram received: session.Receive(datagram, now);
///     foreach (byte[] d in session.Frame(now, input)) socket.Send(d);
///     session.Draw(frameTime);
/// </code>
/// That is CL_Frame's order: the clock runs on, the network is read (and may correct the clock),
/// the input command is stamped with the corrected time and sent, the program draws.
///
/// Nothing in here touches a socket, a wall clock or a renderer, so the test suite runs it against a
/// scripted server and a console program runs it against a real one.
/// </summary>
public sealed class LegacyClientSession : IDisposable
{
    private readonly LegacyQcHost _services;
    private readonly LegacyClientOptions _options;
    private readonly Sink _sink;
    private bool _programPending;
    private bool _clockStarted;
    private bool _worldUpdated;
    private double _lastFrame;
    private float _lastSentMoveTime;
    private byte _pendingImpulse;
    private bool _disposed;
    private string _sentName;
    private int _sentTopColor, _sentBottomColor;
    private string _sentPlayerModel, _sentPlayerSkin;
    private int _sentRate, _sentRateBurstSize;

    public LegacyClientSession(LegacyQcHost services, ConfigInterpreter interpreter, ILegacyPresentation presentation, LegacyClientOptions? options = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        ArgumentNullException.ThrowIfNull(interpreter);
        Presentation = presentation ?? throw new ArgumentNullException(nameof(presentation));
        // [T81] The program and the message handler see the presentation through a gate that drops what a demo seek
        // skips over (sounds, effects) and still answers what the program asks (LegacyQuietPresentation).
        _programPresentation = new VortexArena.Legacy.Replay.LegacyQuietPresentation(presentation, () => FastForwarding, () => _drawingUnseen);
        _options = options ?? new LegacyClientOptions();
        _sink = new Sink(this);
        _sentName = _options.Client.Signon.Name;
        _sentTopColor = _options.Client.Signon.TopColor;
        _sentBottomColor = _options.Client.Signon.BottomColor;
        _sentPlayerModel = _options.Client.Signon.PlayerModel;
        _sentPlayerSkin = _options.Client.Signon.PlayerSkin;
        _sentRate = _options.Client.Signon.Rate;
        _sentRateBurstSize = _options.Client.Signon.RateBurstSize;

        Console = new CsqcConsole(interpreter, services) { SendToServer = text => Client!.SendStringCommand(text) };
        Handler = new CsqcMessageHandler(State, Console, _programPresentation) { Next = _sink, Clock = Clock, StuffTextFilter = AcceptStuffedText };
        if (!_options.AlwaysDownloadProgram)
            _options.Client.Signon.HaveFile = (name, size, crc) => LocalProgram(name, size, crc) is not null;
        Client = new DpClient(Handler, _options.Client);
        State.MovementEnabled = _options.PredictMovement;
        UpdateEngineCvar("net_connecttimeout");
        UpdateEngineCvar("net_messagetimeout");
        UpdateEngineCvar("cl_nettimesyncboundmode");
        UpdateEngineCvar("cl_nettimesyncfactor");
        UpdateEngineCvar("cl_nettimesyncboundtolerance");
        UpdateEngineCvar("cl_nolerp");
        UpdateEngineCvar("cl_lerpexcess");
        UpdateEngineCvar("cl_movement");
        UpdateEngineCvar("cl_movement_replay");
        UpdateEngineCvar("cl_movement_minping");
        UpdateEngineCvar("cl_movement_track_canjump");
        UpdateEngineCvar("crypto_aeslevel");
        services.CvarChanged += UpdateEngineCvar;
        Client.MessageStarting += Handler.BeginMessage;
        Client.MessageFinished += OnMessageFinished;
        Client.Signon.Note += text =>
        {
            Note(text);
            services.Print(text + "\n");
        };
        if (_options.Packages is { } packages)
        {
            Client.Signon.Packages = packages;
            // DarkPlaces loads the world when its curl downloads are done; a level that announces some waits for them.
            Handler.DeferLevelLoad = () => Client.StuffedCommandPending("curl");
            Client.Signon.FileDownloaded += result =>
            {
                string? error = packages.AcceptInBand(result.Name, result.Data, result.Crc);
                Note(error is null
                    ? $"{result.Name} ({result.Data.Length} bytes, CRC {result.Crc}) arrived through the game connection and was added to the search path"
                    : $"{result.Name} arrived through the game connection but was not used: {error}");
                if (error is not null) Client.Signon.FallbackLog.Add($"{result.Name} was not used: {error}");
            };
        }
    }

    /// <summary>The package downloads, or null (<see cref="LegacyClientOptions.Packages"/>).</summary>
    public VortexArena.Legacy.Downloads.LegacyPackageDownloads? Packages => _options.Packages;
    private int _mountsAtLevelStart;

    public DpClient Client { get; }
    public CsqcClientState State { get; } = new();
    public CsqcConsole Console { get; }
    public CsqcMessageHandler Handler { get; }
    public ILegacyPresentation Presentation { get; }
    private readonly ILegacyPresentation _programPresentation;
    public DpClientClock Clock { get; } = new();
    /// <summary>Engine-side movement prediction (CL_ClientMovement_Replay) for non-CSQC servers.</summary>
    public DpClientMovement Movement { get; } = new();
    /// <summary>The loaded client program, or null: before the level's is loaded, or when the server has none.</summary>
    public CsqcHost? Host { get; private set; }

    /// <summary>Why the server's client program could not be started, or null. The connection goes on
    /// without it, but nothing the program was to decode can be decoded.</summary>
    public string? ProgramError { get; private set; }

    /// <summary>
    /// Why this level cannot be entered although the game data has its map: the presentation could not load
    /// the file (<see cref="ILegacyPresentation.WorldLoadError"/>: an unsupported or damaged map). Set when the
    /// level's program would have been started; the program is then not started and nothing more is sent for
    /// this level. The owner leaves the server and shows the reason, exactly as for a map that is missing
    /// (<see cref="DpSignon.MissingWorld"/>). DarkPlaces would enter an empty world.
    /// </summary>
    public string? WorldError { get; private set; }
    /// <summary>Client programs started on this session (one per level).</summary>
    public int ProgramsStarted { get; private set; }
    /// <summary>Calls of CSQC_UpdateView, and how many of them faulted.</summary>
    public long FramesDrawn { get; private set; }
    public long FramesFaulted { get; private set; }
    /// <summary>svc_entities frames received.</summary>
    public long EntityFrames { get; private set; }
    /// <summary>Server messages that did not parse to their end (a desync or a protocol error).</summary>
    public long MessagesNotDecoded { get; private set; }
    /// <summary>The first such message's outcome, with the program's desync if it was the program's.</summary>
    public string? FirstUndecoded { get; private set; }
    /// <summary>What happened, for a log: level changes, program loads, faults. Never chat or prints.</summary>
    public event Action<string>? Event;
    /// <summary>
    /// Receives the server messages that are neither client state nor the program's to decode, but the
    /// engine's to present: svc_sound, svc_stopsound, svc_spawnstaticsound, svc_particle, svc_effect,
    /// svc_pointparticles, svc_trailparticles, svc_spawnstatic, svc_spawnbaseline, svc_cdtrack and the
    /// entity frames. Null drops them, which is what a session without a renderer wants.
    /// </summary>
    public IDpClientHandler? EngineMessages { get; set; }
    /// <summary>Where the running program came from: "from the game data", "from the download cache" or
    /// "downloaded". Null before one is loaded.</summary>
    public string? ProgramSource { get; private set; }

    private void Note(string text) => Event?.Invoke(text);

    /// <summary>
    /// [T81] The frame clock goes on from <paramref name="now"/>: the next <see cref="BeginFrame"/> advances by the
    /// time since then. A demo timeline calls it after a seek, so the frame after a restart moves the clock as any
    /// frame does (a new session's first frame otherwise counts as none, and the playback stalled a frame behind
    /// where linear play would be) and the seconds a long seek took are not added to the next frame.
    /// </summary>
    public void ResumeFrameClock(double now)
    {
        if (!double.IsFinite(now)) return;
        _lastFrame = now;
        _clockStarted = true;
    }

    /// <summary>CL_EstablishConnection.</summary>
    public void Connect(double now)
    {
        _lastFrame = now;
        _clockStarted = false;
        Clock.Reset();
        State.PeerAddress = _options.Client.Crypto.PeerAddress;
        State.ActivePeerCrypto = null;
        Client.Connect(now);
    }

    // ---- demo playback (cl_demo.c CL_PlayDemo_f, CL_ReadDemoMessage) --------------------------------------

    private DpDemoReader? _demo;
    private Stream? _demoStream;

    /// <summary>True while a recording is being played (cls.demoplayback).</summary>
    public bool DemoPlaying => _demo is not null;
    /// <summary>Recorded messages handed to the parser so far.</summary>
    public int DemoMessages { get; private set; }
    /// <summary>cls.demopaused (the "pausedemo" command): no message is read and the clock stands still, so
    /// every frame drawn is the same instant of the recording.</summary>
    public bool DemoPaused { get; set; }
    /// <summary>Developer aid for comparing a frame with DarkPlaces: the playback pauses itself after the first
    /// message whose server time is at least this (the message a "pausedemo" was written into for DarkPlaces),
    /// with the clock on that message's time. Negative: never.</summary>
    public double DemoPauseAt { get; set; } = -1;

    /// <summary>
    /// [T81] The replay timeline's rate (1 = recorded speed). Multiplied with the viewer's <c>slowmo</c> /
    /// <c>host_timescale</c> into <see cref="DpClientClock.ClientTimeScale"/> every frame of a demo, as DarkPlaces
    /// scales a demo's client frame. Ignored on a live connection.
    /// </summary>
    public double DemoSpeed { get; set; } = 1;

    /// <summary>
    /// [T81] Seed for everything the client program draws at random during this playback (and the clock behind
    /// its gettime), or null for the unseeded behaviour of play. With a seed, the program's random numbers are
    /// reseeded before every recorded message and every drawn frame from (seed, position in the recording), so they
    /// depend only on where the playback is: a seek and a linear play to the same instant agree. Set before
    /// <see cref="PlayDemo"/>; the demo timeline sets it from the file (<see cref="Replay.DpDemoIndex.Seed"/>).
    /// </summary>
    public int? DemoSeed { get; set; }

    /// <summary>
    /// [T81] At the end of the recording, hold on its last frame (<see cref="DemoAtEnd"/>) instead of ending the
    /// connection, so a timeline can seek back. Off: DarkPlaces' behaviour, the session disconnects when the
    /// recording ends (what the command-line <c>--legacy-demo</c> run and the parity harness rely on).
    /// </summary>
    public bool HoldDemoAtEnd { get; set; }

    /// <summary>[T81] The recording has ended and <see cref="HoldDemoAtEnd"/> is holding its last frame.</summary>
    public bool DemoAtEnd { get; private set; }

    /// <summary>
    /// [T81] True while <see cref="FastForwardDemo"/> runs with its sounds and effects dropped: the engine's own
    /// presentation messages do not reach <see cref="EngineMessages"/> and the program's sounds and effects do not
    /// reach the presentation (<see cref="Replay.LegacyQuietPresentation"/>).
    /// </summary>
    public bool FastForwarding { get; private set; }

    /// <summary>
    /// CL_PlayDemo_f: play a DarkPlaces recording in place of a connection. The stream is the session's from
    /// here on. <paramref name="timeDemo"/> is cls.timedemo: one message a frame, as fast as frames come.
    /// The owner calls <see cref="ReadDemo"/> once a frame where it would hand over datagrams.
    /// </summary>
    public void PlayDemo(Stream demo, double now, bool timeDemo = false)
    {
        _demoStream = demo ?? throw new ArgumentNullException(nameof(demo));
        _demo = new DpDemoReader(demo);
        DemoMessages = 0;
        DemoAtEnd = false;
        _demoStamp = double.NaN;
        State.IsDemo = true;
        State.TimeDemo = timeDemo;
        _lastFrame = now;
        _clockStarted = false;
        _worldUpdated = false;
        Clock.Reset();
        Clock.Demo = true;
        Clock.TimeDemo = timeDemo;
        if (DemoSeed is not null)
        {
            // [T81] The program's "real time" (cltime, gettime, and the one-second delay before a freed entity number
            // is handed out again) runs on the recording's clock: on the stopwatch, which entity number a new entity
            // got depended on how fast the machine played the recording, and a seek could not reproduce it.
            // The clock stands still while the playback is paused or held at its end, but DarkPlaces' realtime does not:
            // what the program does each drawn frame (entities it spawns and frees, HUD animations) needs a clock that
            // runs while a frame is drawn. So the frames that do not move the recording add their wall time on top
            // (_demoRealOffset) - a constant shift for everything after them, which leaves an unpaused playback's
            // numbers as they were.
            _demoRealOffset = 0;
            _demoRealTime = () => State.Time + _demoRealOffset;
            _services.RealTimeSource = _demoRealTime;
        }
        Client.BeginDemo(now);
    }

    /// <summary>
    /// CL_ReadDemoMessage: a timedemo reads one message per frame, including signon. Normal playback reads
    /// through signon and then reads messages whose time has come. Recorded view angles and client state
    /// interpolate via <see cref="UpdateWorld"/>, as cl_main.c does. Returns false once the recording has ended.
    /// </summary>
    public bool ReadDemo()
    {
        if (_demo is not { } demo) return false;
        _worldUpdated = false;
        if (DemoPaused || DemoAtEnd) return true;   // "LadyHavoc: pausedemo"
        while (Client.State == DpClientState.Connected)
        {
            bool signedOn = State.Signon >= DpProtocol.Signons;
            if (signedOn && !Clock.TimeDemo && Clock.Time < Clock.ServerTime) break;
            if (!ReadNextDemoMessage(demo)) break;
            if (signedOn && DemoPauseAt >= 0 && Clock.ServerTime >= DemoPauseAt)
            {
                DemoPauseAt = -1;
                DemoPaused = true;
                Clock.HoldAtServerTime();
                break;
            }
            if (Clock.TimeDemo) break;
        }
        if (Client.State != DpClientState.Connected)
        {
            CloseDemo();
            return false;
        }
        UpdateDemoView();
        return true;
    }

    /// <summary>
    /// [T81] A demo seek: read the recording up to the instant <paramref name="serverTime"/> (the session clock's
    /// reading, in the level that begins at message <paramref name="throughMessage"/>) in one call, with nothing
    /// drawn. What is read is EXACTLY what linear play has read when its clock reaches that instant - every message
    /// stamped at or before it, plus the one after it that CL_ReadDemoMessage reads ahead so it has two stamps to
    /// interpolate between - because it is the same loop with the clock put on the target (<see cref="DpClientClock.JumpTo"/>)
    /// instead of walked there. Before signon everything is read, as in play. With <paramref name="quiet"/> the
    /// sounds, effects and prints of the skipped span are dropped (<see cref="FastForwarding"/>); a forward
    /// <c>demo_step</c> plays its few frames through instead. A target behind the clock reads nothing (going back
    /// needs a fresh session: <see cref="Replay.LegacyDemoTimeline"/>). Returns the messages read.
    /// </summary>
    public int FastForwardDemo(double serverTime, int throughMessage = 0, bool quiet = true)
    {
        if (_demo is not { } demo || Clock.TimeDemo || !double.IsFinite(serverTime)) return 0;
        int before = DemoMessages;
        int? targetLevel = null;
        FastForwarding = quiet;
        try
        {
            while (Client.State == DpClientState.Connected && !DemoAtEnd)
            {
                bool signedOn = State.Signon >= DpProtocol.Signons;
                // throughMessage is a zero-based index; wait until that message has actually been parsed.
                if (signedOn && DemoMessages > throughMessage)
                {
                    // Read-ahead on the last frame can start a new map. Finish its signon, but never chase
                    // the previous map's timestamp on the new clock.
                    targetLevel ??= LevelsBegun;
                    if (LevelsBegun != targetLevel) break;
                    if (DemoMessages == before && Clock.Time > serverTime) break;

                    // NetworkTimeReceived jumps over gaps longer than 100 ms in free play. A seek or
                    // fixed step still draws the requested instant, even when read-ahead jumped past it.
                    if (Clock.Time != serverTime) Clock.JumpTo(serverTime);
                    if (Clock.ServerTime > serverTime) break;
                }
                if (!ReadNextDemoMessage(demo)) break;
            }
        }
        finally
        {
            FastForwarding = false;
        }
        if (Client.State != DpClientState.Connected)
        {
            CloseDemo();
            return DemoMessages - before;
        }
        UpdateDemoView();
        return DemoMessages - before;
    }

    // One recorded message into the parser; false at the end (the connection ended, or the recording is held at its
    // last frame).
    private bool ReadNextDemoMessage(DpDemoReader demo)
    {
        bool read = demo.TryReadMessage(out DpDemoMessage message);
        // [T81] CL_Stop_f ends every recording with a lone svc_disconnect. Held at the end, that goodbye is the end of
        // the file, not of the connection: the playback stays on its last frame and can be sought back from.
        bool goodbye = read && HoldDemoAtEnd && message.Data is [(byte)Svc.Disconnect];
        if (!read || goodbye)
        {
            Note(demo.Error is { } error ? "the demo stopped: " + error : $"the demo ended after {DemoMessages} messages");
            if (HoldDemoAtEnd)
            {
                // Hold on the last frame: the clock stands on the newest stamp and nothing more is read.
                DemoAtEnd = true;
                Clock.HoldAtServerTime();
                if (State.Signon >= DpProtocol.Signons) State.Time = Clock.Time;
            }
            else Client.EndDemo();
            return false;
        }
        // [T81] The program's random numbers before this message depend only on which message it is, and so does the
        // time it is told (see DeterministicDemoTime).
        if (DemoSeed is int seed)
        {
            Host?.SeedRandom(MixSeed(seed, DemoMessages, 0));
            if (State.Signon >= DpProtocol.Signons && double.IsFinite(_demoStamp)) State.Time = _demoStamp;
        }
        DemoMessages++;
        State.ApplyDemoAngles(new QcVector(message.ViewAngles.X, message.ViewAngles.Y, message.ViewAngles.Z));
        _recordingDepth++;
        try { Client.ReceiveDemoMessage(message.Data); }
        finally { _recordingDepth--; }
        return true;
    }

    // CL_LerpPoint, then "interpolate the angles if playing a demo".
    private void UpdateDemoView()
    {
        double span = Math.Min(Clock.ServerTime - Clock.ServerPrevTime, 0.1);
        double frac = span <= 0 || Clock.TimeDemo ? 1 : Math.Clamp((Clock.Time - (Clock.ServerTime - span)) / span, 0, 1);
        QcVector a1 = State.MViewAngles1, a0 = State.MViewAngles0;
        State.ViewAngles = new QcVector(LerpAngle(a1.X, a0.X, frac), LerpAngle(a1.Y, a0.Y, frac), LerpAngle(a1.Z, a0.Z, frac));
        if (State.Signon >= DpProtocol.Signons) State.Time = Clock.Time;

        static float LerpAngle(float from, float to, double frac)
        {
            float d = to - from;
            if (d > 180) d -= 360;
            else if (d < -180) d += 360;
            return (float)(from + frac * d);
        }
    }

    // [T81] The recording's clock as the program's real time, while this session has it installed.
    private Func<double>? _demoRealTime;

    // [T81] Wall seconds of the frames that drew without moving the recording (paused, held at the end).
    private double _demoRealOffset;

    // [T81] Depth of the calls that run the recording's code: a recorded message's parse (its stuffed text and the
    // program's entry points) and the program's frames and start.
    private int _recordingDepth;

    /// <summary>
    /// [T81] The program's "real time" in a seeded playback: the recording's clock, plus the wall time of every frame
    /// drawn while it stood still. Null when the session does not set it (a live connection, an unseeded playback).
    /// </summary>
    public double? DemoRealTime => _demoRealTime?.Invoke();

    /// <summary>
    /// [T81] True while code that came with the recording is running and the player's own text is not: a recorded
    /// message is being parsed (its stuffed text, the client program's entry points), the program is drawing or
    /// starting, or a command from untrusted text (a stuffed line, the program's localcmd, or what either left
    /// behind: an alias's rest, a deferred command) is running at any time. The demo time controls refuse to run
    /// then; the cvars a recording sets then are undone by a backward seek (<see cref="Replay.LegacyDemoCvarJournal"/>).
    /// </summary>
    public bool RunningRecordingCode => _demo is not null
        && (Console.ExecutingUntrustedText || (_recordingDepth > 0 && !Console.ExecutingPlayerText));

    // [T81] The newest svc_time of the recording read so far (NaN before the first of a level).
    private double _demoStamp = double.NaN;

    /// <summary>[T81] Levels this session has begun (svc_serverinfo messages): the level of a recording it is in is
    /// <c>LevelsBegun - 1</c>, which a timeline needs to read the clock (each level's server time starts over).</summary>
    public int LevelsBegun { get; private set; }

    // [T81] True while DrawUnseen runs: the program draws, nothing reaches the screen or the speakers.
    private bool _drawingUnseen;

    /// <summary>
    /// [T81] One frame of the program drawing (<see cref="Draw"/>) with nothing of it seen or heard: the scene and 2D
    /// drawing, the sounds and the effects are dropped (<see cref="Replay.LegacyQuietPresentation"/>). A demo seek's
    /// warm-up: the last moment before the target is played with the program drawing, so what it keeps from frame to
    /// frame (zoom and fade smoothing, the entities it spawns to draw names and tags) has run in as in play.
    /// </summary>
    public bool DrawUnseen(double frameTime)
    {
        bool fastForwarding = FastForwarding;
        FastForwarding = true;
        _drawingUnseen = true;
        // A seek draws only a second of UI. Compiling hundreds of cold HUD functions here
        // costs more than those hidden draws, especially if there is no visible frame before EOF.
        var vm = Host?.Vm;
        bool deferred = vm?.DeferCompilation ?? false;
        if (vm is not null) vm.DeferCompilation = true;
        try { return Draw(frameTime); }
        finally
        {
            if (vm is not null) vm.DeferCompilation = deferred;
            _drawingUnseen = false;
            FastForwarding = fastForwarding;
        }
    }

    /// <summary>
    /// [T81] One recorded frame further, exactly: the clock is put on the next stamp the recording holds (the one
    /// linear play has read ahead) and the message after it is read ahead in turn, with the sounds and effects
    /// played. Goes by the session's own parse, not by an index of the file, so a frame whose stamp is not the
    /// first byte of its message is not skipped. False when there is no next frame (the end, or not signed on).
    /// </summary>
    public bool StepDemoFrame()
    {
        if (_demo is null || DemoAtEnd || Clock.TimeDemo || State.Signon < DpProtocol.Signons || Client.State != DpClientState.Connected) return false;
        int level = LevelsBegun;
        // The clock may stand on the newest stamp (a step before, or the end of a seek): then the next one has to be
        // read first. A few reads at most: a message may carry no new stamp.
        for (int attempt = 0; attempt < 64; attempt++)
        {
            if (Clock.ServerTime > Clock.Time)
            {
                FastForwardDemo(Clock.ServerTime, quiet: false);
                return true;
            }
            if (FastForwardDemo(Clock.Time + 1e-6, quiet: false) == 0) return false;
            if (LevelsBegun != level || DemoAtEnd || Client.State != DpClientState.Connected || State.Signon < DpProtocol.Signons) return true;
        }
        return false;
    }

    /// <summary>
    /// [T81] The <c>time</c> the client program is told while it parses a recorded message, in a seeded playback
    /// (<see cref="DemoSeed"/>). DarkPlaces tells it cl.time - the FRAME's clock, which sits somewhere between the
    /// previous stamp and one frame past it, depending on the frame rate. A program that stores <c>time</c> in an
    /// entity it updates (animation starts, teleport and fade times) would then hold different numbers after a seek
    /// (whose clock is the target) than after playing there (whose clock was each frame's). So a seeded playback
    /// tells it a time that depends only on the recording: the previous stamp, or the new one across a gap of more
    /// than 0.1 s (where DarkPlaces' demo clock jumps to it: "treat it as an instant change in time"). That is never
    /// more than one frame from what DarkPlaces would have said. Frames (CSQC_UpdateView) still see the clock.
    /// </summary>
    public static double DeterministicDemoTime(double previousStamp, double stamp)
        => !double.IsFinite(previousStamp) || stamp - previousStamp > 0.1 || stamp < previousStamp ? stamp : previousStamp;

    /// <summary>
    /// [T81] Commands a recording's stuffed text may not run while it plays: the time controls (demo_seek and its
    /// relatives, registered by the game on the same console). A text that names one plainly is dropped whole and
    /// noted. Without a refusal, a crafted recording could stuff <c>demo_seek 0</c> and replay itself forever - the
    /// reason DarkPlaces' own <c>playdemo</c> is refused from a server's text too. Empty by default; the owner fills
    /// it. This word filter is only the first line: the interpreter takes quoted names, <c>$cvar</c> expansion and
    /// aliases, so the commands themselves must also ask <see cref="RefusesPlaybackCommand"/>, which goes by where
    /// the command came from rather than how it is spelled.
    /// </summary>
    public ISet<string> DemoRefusedCommands { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// [T81] For a playback command's handler: true (and noted) when the command is being run by the recording -
    /// its stuffed text or its client program, however spelled (<see cref="RunningRecordingCode"/>) - and must not
    /// run. False for the player's own: typed, bound, a demo_at trigger, or called by the owner directly.
    /// </summary>
    public bool RefusesPlaybackCommand(string name)
    {
        if (!RunningRecordingCode) return false;
        Note($"the recording ran the playback command \"{name}\" and it was refused");
        return true;
    }

    private bool AcceptStuffedText(string text)
    {
        if (_demo is null || DemoRefusedCommands.Count == 0 || !NamesRefusedCommand(text, DemoRefusedCommands)) return true;
        Note("the recording's text named a playback command and was not run: " + text.Trim());
        return false;
    }

    /// <summary>True when any command of <paramref name="text"/> (split at ';' and line ends, outside quotes) starts
    /// with a word in <paramref name="names"/>.</summary>
    public static bool NamesRefusedCommand(string text, ISet<string> names)
    {
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == ';')) i++;
            int start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not (';' or '"')) i++;
            if (i > start && names.Contains(text[start..i])) return true;
            bool quoted = false;
            while (i < text.Length && (quoted || text[i] is not (';' or '\n')))
            {
                if (text[i] == '"') quoted = !quoted;
                i++;
            }
        }
        return false;
    }

    /// <summary>[T81] One seed from the demo's and a position in it (splitmix64's finaliser: every input bit moves
    /// every output bit, so neighbouring messages get unrelated sequences).</summary>
    public static int MixSeed(int seed, long a, long b)
    {
        ulong z = unchecked((ulong)(uint)seed * 0x9E3779B97F4A7C15UL ^ (ulong)a * 0xBF58476D1CE4E5B9UL ^ (ulong)b * 0x94D049BB133111EBUL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return unchecked((int)(uint)(z ^ (z >> 32)));
    }

    /// <summary>
    /// The start of a client frame: "cl.oldtime = cl.time; cl.time += clframetime". It comes before
    /// the frame's datagrams are handed over, because a server time stamp among them corrects the
    /// clock as it stands after this step.
    /// </summary>
    public void BeginFrame(double now)
    {
        double frameTime = _clockStarted ? Math.Max(0, now - _lastFrame) : 0;
        _clockStarted = true;
        _lastFrame = now;
        _worldUpdated = false;
        // Cbuf_Frame comes first in Host_Frame: deferred commands that are due, and the end of a "wait".
        Console.NewFrame(now);
        if (Client.State != DpClientState.Connected) return;
        if (_demo is not null)
        {
            // [T81] The viewer's slowmo (host_timescale) and the timeline's speed run a recording's clock; a live
            // connection keeps 1 - it must follow the server.
            double hostScale = _services.TryCvarFloat("host_timescale", out float h) && float.IsFinite(h) && h > 0 ? h : 1;
            Clock.ClientTimeScale = hostScale * (double.IsFinite(DemoSpeed) && DemoSpeed > 0 ? DemoSpeed : 1);
        }
        bool frozen = State.Paused || DemoPaused || DemoAtEnd;
        // [T81] A frame that does not move the recording still passes for the program's real time (see PlayDemo).
        if (frozen && _demoRealTime is not null && double.IsFinite(frameTime)) _demoRealOffset += Math.Min(frameTime, 1.0);
        Clock.Advance(frameTime, frozen);
        if (State.Signon >= DpProtocol.Signons) State.Time = Clock.Time;
    }

    /// <summary>One datagram from the server.</summary>
    public void Receive(ReadOnlySpan<byte> datagram, double now)
    {
        _worldUpdated = false;
        DpClientState before = Client.State;
        Client.Receive(datagram, now);
        if (before != DpClientState.Connected && Client.State == DpClientState.Connected)
            SyncConnectedCryptoState();
    }

    private void SyncConnectedCryptoState()
    {
        if (Client.CryptoAuthenticated || Client.EncryptLevel > 0 || !string.IsNullOrEmpty(Client.PeerIdFp))
        {
            PeerCryptoInfo info = new(
                Client.PeerKeyFp,
                Client.PeerIdFp,
                Client.PeerIdStatus,
                Client.EncryptLevel,
                Client.CryptoAuthenticated);
            State.ActivePeerCrypto = info;
            if (!string.IsNullOrEmpty(_options.Client.Crypto.PeerAddress))
                _options.Client.Crypto.IdentityStore?.RecordPeerCrypto(_options.Client.Crypto.PeerAddress, info);
        }
    }

    /// <summary>
    /// CL_UpdateWorld (cl_main.c:2054-2090): computes the frame's interpolation point, interpolates
    /// player state (view angles while spectating or playing a demo, punchangle, punchvector, velocity,
    /// viewzoom), and updates the view entity's interpolated origin. Called before the presentation starts
    /// the frame's view and before <see cref="Draw"/>; <see cref="Draw"/> calls it automatically if the
    /// owner did not.
    /// </summary>
    public void UpdateWorld()
    {
        _worldUpdated = true;
        if (Client.State != DpClientState.Connected || State.Signon < DpProtocol.Signons) return;
        float? excessOverride = Clock.BoundMode == 1 ? null : State.EffectiveLerpExcess;
        float frac = Clock.LerpPoint(excessOverride);
        State.Time = Clock.Time;
        State.LerpPlayer(frac);
        UpdateMoveVars();
        Movement.Replay(State, Presentation.World);
        State.UpdateViewEntityOrigin();
    }

    /// <summary>
    /// The frame's send (CL_SendMove): the input becomes the command at the head of the history,
    /// and the connection decides whether a packet goes out. Returns the datagrams to send, valid
    /// until the next call.
    /// </summary>
    public IReadOnlyList<byte[]> Frame(double now, in LegacyInput input)
    {
        if (Client.State != DpClientState.Connected) return Client.Update(now);

        // Curl_Frame: finished package downloads are mounted; when the last one the level waits for has
        // ended, its loading goes on ("cl_begindownloads").
        if (_options.Packages is { } packages && packages.Update())
        {
            if (packages.Failures.Count > 0) Note("package downloads for this level failed: " + string.Join("; ", packages.Failures));
            Client.ContinueDownloads();
            TryStartProgram();
        }

        bool signedOn = State.Signon >= DpProtocol.Signons;
        UpdateMoveVars();

        // CL_SendMove: "we build up cl.cmd and then decide whether to send or not; we store this into
        // cl.movecmd[0] for prediction each frame even if we do not send, to make sure that
        // prediction is instant".
        if (input.Impulse != 0) _pendingImpulse = input.Impulse;
        uint sequence = Client.Channel.OutgoingUnreliableSequence;
        float time = (float)State.Time;
        double commandFrameTime = Math.Clamp(time - _lastSentMoveTime, 0.0, 0.255);
        if (commandFrameTime > 0.25) commandFrameTime = 0.1;   // ridiculous value rejection (matches qw)
        CsqcUserCommand command = new()
        {
            Sequence = sequence, ViewAngles = State.ViewAngles, ForwardMove = input.ForwardMove, SideMove = input.SideMove, UpMove = input.UpMove,
            Buttons = input.Buttons, FrameTime = (float)commandFrameTime, Crouch = (input.Buttons & 16) != 0,
            CanJump = sequence <= 1 || State.MoveCommands[0].CanJump,
        };
        // always dump the first two moves, because they may contain leftover inputs from the last level
        if (sequence <= 2) command.ForwardMove = command.SideMove = command.UpMove = command.Buttons = 0;
        State.MoveCommands[0] = command;
        State.MovementReplay = true;

        if (signedOn)
            Client.QueueMove(new DpUserCmd
            {
                Predicted = _options.PredictMovement, Time = time,
                ViewAngles = new Vector3(State.ViewAngles.X, State.ViewAngles.Y, State.ViewAngles.Z),
                ForwardMove = command.ForwardMove, SideMove = command.SideMove, UpMove = command.UpMove,
                Buttons = command.Buttons, Impulse = sequence <= 2 ? (byte)0 : _pendingImpulse,
            });

        IReadOnlyList<byte[]> outgoing = Client.Update(now);
        if (Client.LastUpdateSentMove)
        {
            // "update the cl.movecmd array which holds the most recent moves, because we now need a
            // new slot for the next input" (cl_input.c:2171-2176): zero [0]'s frametime so
            // CL_ClientMovement_Replay never double-steps the just-sent command while getinputstate
            // (which scans without breaking) still reads [1]'s full frametime.
            State.PushMoveCommand(command);
            State.MoveCommands[0].FrameTime = 0;
            _lastSentMoveTime = time;
            _pendingImpulse = 0;   // "clear impulse"
        }
        State.ServerMoveSequence = Client.ServerMoveSequence;
        return outgoing;
    }

    /// <summary>
    /// The rest of the frame: run the console's command buffer and have the program draw
    /// (CL_VM_UpdateView). Does nothing until the client is in the game with a program. Returns
    /// false if the program faulted in this frame.
    /// </summary>
    public bool Draw(double frameTime)
    {
        if (!_worldUpdated) UpdateWorld();
        if (Host is not { Initialized: true } host || State.Signon < DpProtocol.Signons) return true;
        _recordingDepth++;
        try { return DrawProgram(host, frameTime); }
        finally { _recordingDepth--; }
    }

    private bool DrawProgram(CsqcHost host, double frameTime)
    {
        // CL_Frame begins with CL_VM_PreventInformationLeaks.
        host.PreventInformationLeaks();
        Console.Execute();
        // Curl_Frame: the replies to the program's uri_get requests, between its entry points and before it draws.
        host.DeliverUriReplies();
        int faults = host.FaultCount;
        // [T81] A frame's random numbers depend only on where in the recording it is drawn.
        if (DemoSeed is int seed && _demo is not null)
            host.SeedRandom(MixSeed(seed, DemoMessages, BitConverter.DoubleToInt64Bits(Clock.Time)));
        host.UpdateView(_options.ViewWidth, _options.ViewHeight, frameTime);
        FramesDrawn++;
        Console.Execute();
        if (host.FaultCount == faults) return true;
        FramesFaulted++;
        if (FramesFaulted == 1) Note("CSQC_UpdateView faulted: " + host.Faults[^1].Message);
        return false;
    }

    /// <summary>CL_KeepaliveMessage, for an owner to call from inside long loading work: the
    /// datagrams to send at once (usually none). See <see cref="DpClient.KeepAlive"/>.</summary>
    public IReadOnlyList<byte[]> KeepAlive(double now) => Client.KeepAlive(now);

    /// <summary>CL_DisconnectEx: say goodbye, shut the program down. The farewell datagrams are returned.</summary>
    public IReadOnlyList<byte[]> Disconnect(double now)
    {
        Client.Disconnect(now);
        State.ActivePeerCrypto = null;
        IReadOnlyList<byte[]> outgoing = Client.Update(now);
        UnloadProgram();
        return outgoing;
    }

    private bool CanSendUserinfo => Client.State == DpClientState.Connected && !Client.DemoPlayback && Client.Signon.Stage >= 1;

    private void SyncSentUserinfoFromSignon()
    {
        DpSignonConfig signon = _options.Client.Signon;
        _sentName = signon.Name;
        _sentTopColor = signon.TopColor;
        _sentBottomColor = signon.BottomColor;
        _sentPlayerModel = signon.PlayerModel;
        _sentPlayerSkin = signon.PlayerSkin;
        _sentRate = signon.Rate;
        _sentRateBurstSize = signon.RateBurstSize;
    }

    private void UpdateEngineCvar(string name)
    {
        // Live userinfo cvars (DarkPlaces cl_main.c / cl_cmd.c): keep DpSignonConfig current for future
        // level signons and immediately transmit matching clc_stringcmd updates while connected.
        if (name.Equals("_cl_name", StringComparison.OrdinalIgnoreCase) || name.Equals("name", StringComparison.OrdinalIgnoreCase))
        {
            string clean = SanitizeUserinfoValue(_services.CvarString(name));
            if (string.IsNullOrWhiteSpace(clean)) return;
            _options.Client.Signon.Name = clean;
            if (CanSendUserinfo && !string.Equals(clean, _sentName, StringComparison.Ordinal))
            {
                _sentName = clean;
                Client.SendStringCommand($"name \"{clean}\"");
            }
            return;
        }
        if (name.Equals("_cl_color", StringComparison.OrdinalIgnoreCase))
        {
            if (!_services.TryCvarFloat(name, out float colorFloat) || !float.IsFinite(colorFloat)) return;
            int packed = (int)colorFloat;
            int top = (packed >> 4) & 15, bottom = packed & 15;
            _options.Client.Signon.TopColor = top;
            _options.Client.Signon.BottomColor = bottom;
            if (CanSendUserinfo && (top != _sentTopColor || bottom != _sentBottomColor))
            {
                _sentTopColor = top;
                _sentBottomColor = bottom;
                Client.SendStringCommand(string.Create(CultureInfo.InvariantCulture, $"color {top} {bottom}"));
            }
            return;
        }
        if (name.Equals("_cl_playermodel", StringComparison.OrdinalIgnoreCase) || name.Equals("playermodel", StringComparison.OrdinalIgnoreCase))
        {
            string clean = SanitizeUserinfoValue(_services.CvarString(name), allowSemicolon: false);
            _options.Client.Signon.PlayerModel = clean;
            if (CanSendUserinfo && clean.Length > 0 && !string.Equals(clean, _sentPlayerModel, StringComparison.Ordinal))
            {
                _sentPlayerModel = clean;
                Client.SendStringCommand(clean.Contains(' ') ? $"playermodel \"{clean}\"" : $"playermodel {clean}");
            }
            return;
        }
        if (name.Equals("_cl_playerskin", StringComparison.OrdinalIgnoreCase) || name.Equals("playerskin", StringComparison.OrdinalIgnoreCase))
        {
            string clean = SanitizeUserinfoValue(_services.CvarString(name), allowSemicolon: false);
            _options.Client.Signon.PlayerSkin = clean;
            if (CanSendUserinfo && clean.Length > 0 && !string.Equals(clean, _sentPlayerSkin, StringComparison.Ordinal))
            {
                _sentPlayerSkin = clean;
                Client.SendStringCommand(clean.Contains(' ') ? $"playerskin \"{clean}\"" : $"playerskin {clean}");
            }
            return;
        }
        if (name.Equals("_cl_rate", StringComparison.OrdinalIgnoreCase) || name.Equals("rate", StringComparison.OrdinalIgnoreCase))
        {
            if (!_services.TryCvarFloat(name, out float rateFloat) || !float.IsFinite(rateFloat) || rateFloat <= 0) return;
            int rate = Math.Clamp((int)rateFloat, 1000, 10_000_000);
            _options.Client.Signon.Rate = rate;
            if (CanSendUserinfo && rate != _sentRate)
            {
                _sentRate = rate;
                Client.SendStringCommand(string.Create(CultureInfo.InvariantCulture, $"rate {rate}"));
            }
            return;
        }
        if (name.Equals("_cl_rate_burstsize", StringComparison.OrdinalIgnoreCase) || name.Equals("rate_burstsize", StringComparison.OrdinalIgnoreCase))
        {
            if (!_services.TryCvarFloat(name, out float burstFloat) || !float.IsFinite(burstFloat) || burstFloat < 0) return;
            int burst = Math.Clamp((int)burstFloat, 0, 1_000_000);
            _options.Client.Signon.RateBurstSize = burst;
            if (CanSendUserinfo && burst != _sentRateBurstSize)
            {
                _sentRateBurstSize = burst;
                Client.SendStringCommand(string.Create(CultureInfo.InvariantCulture, $"rate_burstsize {burst}"));
            }
            return;
        }

        if (!_services.TryCvarFloat(name, out float value) || !float.IsFinite(value)) return;
        if (name.Equals("net_connecttimeout", StringComparison.OrdinalIgnoreCase))
            _options.Client.ConnectTimeout = value;
        else if (name.Equals("net_messagetimeout", StringComparison.OrdinalIgnoreCase))
            _options.Client.Timeout = value;
        else if (name.Equals("cl_nettimesyncboundmode", StringComparison.OrdinalIgnoreCase))
            Clock.BoundMode = (int)value;
        else if (name.Equals("cl_nettimesyncfactor", StringComparison.OrdinalIgnoreCase))
            Clock.SyncFactor = value;
        else if (name.Equals("cl_nettimesyncboundtolerance", StringComparison.OrdinalIgnoreCase))
            Clock.BoundTolerance = value;
        else if (name.Equals("cl_nolerp", StringComparison.OrdinalIgnoreCase))
            State.NoLerp = value != 0;
        else if (name.Equals("cl_lerpexcess", StringComparison.OrdinalIgnoreCase))
            Clock.LerpExcess = State.LerpExcess = Math.Max(0f, value);
        else if (name.Equals("cl_movement", StringComparison.OrdinalIgnoreCase))
            State.MovementEnabled = _options.PredictMovement = value != 0;
        else if (name.Equals("cl_movement_replay", StringComparison.OrdinalIgnoreCase))
            State.MovementReplayEnabled = value != 0;
        else if (name.Equals("cl_movement_minping", StringComparison.OrdinalIgnoreCase))
            State.MovementMinPing = Math.Max(0f, value);
        else if (name.Equals("cl_movement_track_canjump", StringComparison.OrdinalIgnoreCase))
            State.MovementTrackCanJump = value != 0;
        else if (name.Equals("crypto_aeslevel", StringComparison.OrdinalIgnoreCase))
            _options.Client.Crypto.AesLevel = Math.Clamp((int)value, 0, 3);
    }

    private static string SanitizeUserinfoValue(string raw, bool allowSemicolon = true)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        StringBuilder sb = new(Math.Min(raw.Length, 128));
        for (int i = 0; i < raw.Length && sb.Length < 128; i++)
        {
            char c = raw[i];
            if (c < ' ' || c is '"' or '\r' or '\n') continue;
            if (!allowSemicolon && c == ';') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.CvarChanged -= UpdateEngineCvar;
        if (_demoRealTime is not null && ReferenceEquals(_services.RealTimeSource, _demoRealTime)) _services.RealTimeSource = null;
        CloseDemo();
        UnloadProgram();
        Console.Detach();
        _options.Packages?.Dispose();
        _options.Host?.UriRequests?.Dispose();
    }

    private void CloseDemo()
    {
        _demoStream?.Dispose();
        _demoStream = null;
        _demo = null;
    }

    // CL_UpdateMoveVars: populates full movement physics constants (either from STAT_MOVEVARS_* or
    // cl_movement_* cvars) and updates clock tick rate, timescale, and gravity.
    private void UpdateMoveVars()
    {
        Movement.UpdateMoveVars(State, _services);
        Client.MoveVarsTicRate = Clock.TicRate = Movement.MoveVars.TicRate;
        Clock.TimeScale = Movement.MoveVars.TimeScale;
        if (Movement.MoveVars.Gravity > 0f) State.Gravity = Movement.MoveVars.Gravity;
    }

    // After every server message: a new level unloads the old program; the level's own is loaded
    // once signon stage 1 has been reached and its file is at hand, which is where CL_BeginDownloads
    // calls CL_VM_Init - before "prespawn" has left, so before the server sends anything the program
    // must decode.
    private void OnMessageFinished(DpParseResult result)
    {
        CsqcDesync? desync = Host?.MessageDesync;
        bool serverInfo = Handler.ServerInfoReceived;
        Handler.EndMessage();
        if (result.Status != DpParseStatus.Complete)
        {
            MessagesNotDecoded++;
            if (FirstUndecoded is null)
            {
                FirstUndecoded = $"message {Client.MessagesParsed - 1}: {result}" + (desync is null ? "" : " [" + desync + "]");
                Note("a server message was not decoded to its end: " + FirstUndecoded);
            }
        }

        if (serverInfo)
        {
            UnloadProgram();
            _programPending = true;
            ProgramError = null;
            WorldError = null;
            Clock.Reset();
            _demoStamp = double.NaN;
            LevelsBegun++;
            _lastSentMoveTime = 0;
            _mountsAtLevelStart = _options.Packages?.MountedCount ?? 0;
            Note($"level {State.WorldModel} (\"{State.WorldMessage}\"), {State.MaxClients} player slots");
        }
        TryStartProgram();
    }

    // The program is started when the level's loading is finished as far as downloads go ("prespawn" is
    // queued): after the packages, after the program's own download, after the map check.
    private void TryStartProgram()
    {
        if (!_programPending || Client.Signon.Stage < 1 || !Client.Signon.LoadFinished || Client.Download.Active || Client.State != DpClientState.Connected) return;
        if (State.LevelLoadDeferred || (_options.Packages?.MountedCount ?? 0) != _mountsAtLevelStart)
        {
            State.LevelLoadDeferred = false;
            _mountsAtLevelStart = _options.Packages?.MountedCount ?? 0;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            Presentation.LevelFilesArrived(State);
            Note($"the level's files were loaded after its downloads ({System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} s)");
        }
        if (Presentation.WorldLoadError is { Length: > 0 } worldError)
        {
            // Never a level without its world: no program, no "prespawn" answered by play.
            _programPending = false;
            WorldError = worldError;
            Note($"the level is not entered: {worldError}");
            return;
        }
        StartProgram();
    }

    // The game data's own copy of the program the server names, if it is the same file.
    private byte[]? LocalProgram(string name, int size, int crc)
    {
        if (crc < 0 || name.Length == 0) return null;
        if (_services.FileExists(name) && Matches(_services.ReadFile(name), size, crc) is { } own)
        {
            _localSource = "from the game data";
            return own;
        }
        // "dlcache/csprogs.dat.SIZE.CRC": a program an earlier session downloaded from this or another server.
        if (_options.ProgramCache is { } cache && LegacyQcHost.IsSafePath(name) && Matches(cache(name, size, crc), size, crc) is { } cached)
        {
            _localSource = "from the download cache";
            return cached;
        }
        return null;

        static byte[]? Matches(byte[]? data, int size, int crc) =>
            data is not null && (size < 0 || data.Length == size) && Crc16.Block(data) == crc ? data : null;
    }

    private string _localSource = "from the game data";

    private void StartProgram()
    {
        DpSignon signon = Client.Signon;
        // "csqc_progcrc" negative: the server has no client program, and the engine's own client is all there is.
        if (signon.CsqcProgCrc < 0)
        {
            _programPending = false;
            Note("the server names no client program");
            Presentation.EndLevelLoad(State);
            return;
        }
        byte[]? program = signon.CsprogsData ?? (_options.AlwaysDownloadProgram ? null : LocalProgram(signon.CsqcProgName, signon.CsqcProgSize, signon.CsqcProgCrc));
        if (program is null)
        {
            // A download that failed leaves nothing to wait for; one that has not been asked for yet does.
            if (signon.LastDownload is { } failed && failed.Status != DpDownloadStatus.Completed)
            {
                _programPending = false;
                ProgramError = $"the download of {signon.CsqcProgName} ended with {failed.Status}";
                Note(ProgramError);
            }
            return;
        }
        _programPending = false;
        try
        {
            CsqcHost host = new(program, signon.CsqcProgSize, signon.CsqcProgCrc, _services, Console, _programPresentation, State, _options.Host);
            ProgramsStarted++;
            if (DemoSeed is int seed && _demo is not null)
            {
                // [T81] CSQC_Init's random numbers and every gettime the program reads come from the recording, so a
                // restarted playback (a backward seek) starts the program exactly as the first one did.
                host.SeedRandom(MixSeed(seed, DemoMessages, -1));
                host.SetDirtyTime(_demoRealTime ?? (() => State.Time));
            }
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            bool ok;
            _recordingDepth++;
            try { ok = host.Init(); }
            finally { _recordingDepth--; }
            double seconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            Host = host;
            Handler.Host = host;
            _recordingDepth++;
            try { Console.Execute(); }
            finally { _recordingDepth--; }
            ProgramSource = signon.CsprogsData is null ? _localSource : "downloaded";
            // CL_ParseDownload's "save to disk": a verified download goes to the owner's cache, once.
            if (signon.CsprogsData is not null && signon.CsprogsVerified)
            {
                try { _options.ProgramDownloaded?.Invoke(signon.CsqcProgName, signon.CsqcProgSize, signon.CsqcProgCrc, program); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("the downloaded program could not be cached: " + e.Message); }
            }
            Note($"client program {signon.CsqcProgName} loaded ({program.Length} bytes, crc {host.ProgramCrc}, {ProgramSource}); CSQC_Init {(ok ? "completed" : "FAULTED: " + host.FaultMessage)} in {seconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} s");
            started = System.Diagnostics.Stopwatch.GetTimestamp();
            Presentation.EndLevelLoad(State);
            seconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            if (seconds >= 0.05) Note($"the level's precached models and sounds were made ready in {seconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} s");
        }
        catch (CsqcLoadException e)
        {
            ProgramError = e.Message;
            Note("the client program was refused: " + e.Message);
        }
    }

    private void UnloadProgram()
    {
        if (Host is not { } host) return;
        Handler.Host = null;
        Host = null;
        host.Shutdown();
    }

    // What the connection reports that the program's message handler does not keep itself.
    private sealed class Sink : IDpClientHandler
    {
        private readonly LegacyClientSession _s;
        public Sink(LegacyClientSession session) => _s = session;

        // CL_NetworkTimeReceived is run directly by CsqcMessageHandler via Handler.Clock so
        // CSQC_UpdateNetworkTimes and svc_csqcentities see the exact clamped timestamps immediately.
        public void OnTime(float time)
        {
            if (_s._demo is not null && _s.DemoSeed is not null)
            {
                if (_s.State.Signon >= DpProtocol.Signons) _s.State.Time = DeterministicDemoTime(_s._demoStamp, time);
                _s._demoStamp = time;
            }
        }

        public void OnSignonNum(int stage)
        {
            if (stage == 1) _s.SyncSentUserinfoFromSignon();
            _s.EngineMessages?.OnSignonNum(stage);
        }

        public void OnEntityFrame(in DpEntityFrame frame, DpEntityTable entities)
        {
            _s.EntityFrames++;
            _s.EngineMessages?.OnEntityFrame(frame, entities);
        }

        public void OnDisconnect() => _s.Note("the server ended the connection (svc_disconnect)");

        // The engine's own presentation messages: nothing in the session acts on them.
        // [T81] While a seek fast-forwards, the one-shot sounds and effects of the skipped span are dropped; the
        // persistent ones (static sounds and entities, baselines, the music track, entity frames) still go through.
        public void OnSound(in DpSound sound) { if (!_s.FastForwarding) _s.EngineMessages?.OnSound(sound); }
        public void OnStopSound(int entity, int channel) { if (!_s.FastForwarding) _s.EngineMessages?.OnStopSound(entity, channel); }
        public void OnSpawnStaticSound(in DpStaticSound sound) => _s.EngineMessages?.OnSpawnStaticSound(sound);
        public void OnParticle(in DpParticle particle) { if (!_s.FastForwarding) _s.EngineMessages?.OnParticle(particle); }
        public void OnEffect(in DpEffect effect) { if (!_s.FastForwarding) _s.EngineMessages?.OnEffect(effect); }
        public void OnPointParticles(in DpPointParticles particles) { if (!_s.FastForwarding) _s.EngineMessages?.OnPointParticles(particles); }
        public void OnTrailParticles(in DpTrailParticles trail) { if (!_s.FastForwarding) _s.EngineMessages?.OnTrailParticles(trail); }
        public void OnSpawnStatic(in EntityState state) => _s.EngineMessages?.OnSpawnStatic(state);
        public void OnSpawnBaseline(int entity, in EntityState baseline) => _s.EngineMessages?.OnSpawnBaseline(entity, baseline);
        public void OnCdTrack(int track, int loopTrack) => _s.EngineMessages?.OnCdTrack(track, loopTrack);
        // The prints of a skipped span (chat, kill messages) would flood the console in one frame.
        public void OnPrint(string text) { if (!_s.FastForwarding) _s._services.Print(text); }
        public void OnCenterPrint(string text) { if (!_s.FastForwarding) _s._services.Print(text + "\n"); }
    }
}
