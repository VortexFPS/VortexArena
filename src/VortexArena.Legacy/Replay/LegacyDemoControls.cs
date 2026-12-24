using VortexArena.Common.Config;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;
using VortexArena.Legacy.Protocol;
using VortexArena.Net.Camera;

namespace VortexArena.Legacy.Replay;

/// <summary>
/// Playback commands run at frame end (a seek can replace the session). Developer camera commands and
/// assignments must first take their place among the player's buffered campath and timeline commands.
/// </summary>
public sealed class LegacyDemoControls : IDisposable
{
    public const string DirectorCvar = "cl_camera_director";
    private const int MaxControls = 64;
    private readonly Func<LegacyClientSession> _session;
    private readonly DpCommandBuffer? _menuBuffer;
    private readonly Queue<Action> _frameEnd;
    private readonly Action<string[]> _run;
    private readonly CvarService _cvars;
    private readonly CvarService? _player;
    private readonly ConfigInterpreter? _developer;
    private bool _disposed;

    public LegacyDemoControls(Func<LegacyClientSession> session, DpCommandBuffer? menuBuffer,
        Queue<Action> frameEnd, Action<string[]> run, CvarService cvars, CvarService? player, ConfigInterpreter? developer)
    {
        _session = session;
        _menuBuffer = menuBuffer;
        _frameEnd = frameEnd;
        _run = run;
        _cvars = cvars;
        _player = player;
        _developer = developer;

        Register(DirectorCvar, "", "camera director that replaces the recording's view (empty: the recording's own; see camera_director list)");
        foreach (ActionCamSettings.CvarInfo cvar in ActionCamSettings.Cvars)
            Register(cvar.Name, cvar.DefaultValue, cvar.Help);
        if (player is not null) player.Changed += PlayerAssigned;
        if (developer is not null) developer.CvarReassigned += PlayerAssigned;
    }

    private void Register(string name, string defaultValue, string help)
    {
        _cvars.Register(name, defaultValue, CvarFlags.None, help);
        if (_player?.Has(name) == true) _cvars.Set(name, _player.GetString(name));
    }

    // A backward seek replaces the session's buffer. Games started from Xonotic's menu keep the
    // player's commands in the menu buffer instead, just like LegacyGame.ConsoleCommand.
    private DpCommandBuffer PlayerBuffer => _menuBuffer ?? _session().Console.Buffer;

    public void FromDeveloper(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0 || _session().RefusesPlaybackCommand(argv[0])) return;
        string[] command = argv.ToArray();
        PlayerBuffer.AddPlayerAction(() => QueueCommand(command));
    }

    public void FromSession(IReadOnlyList<string> argv)
    {
        // Test the origin while the alias, stuffed text or localcmd is still running, not at frame end.
        if (argv.Count == 0 || _session().RefusesPlaybackCommand(argv[0]) || _frameEnd.Count >= MaxControls) return;
        QueueCommand(argv.ToArray());
    }

    private void QueueCommand(string[] command) => Enqueue(() => _run(command));

    private void PlayerAssigned(string name)
    {
        if (name != DirectorCvar && !name.StartsWith("cl_actioncam_", StringComparison.Ordinal)) return;
        if (_player?.Has(name) == true && _cvars.Has(name)) ForwardAssignment(name, _player.GetString(name));
    }

    // Snapshot each value now: the same line can contain multiple assignments and commands between them.
    private void ForwardAssignment(string name, string value) =>
        PlayerBuffer.AddPlayerAction(() => Enqueue(() => _cvars.Set(name, value)));

    private void Enqueue(Action action)
    {
        // The menu's command buffer may outlive this demo.
        if (!_disposed && _frameEnd.Count < MaxControls) _frameEnd.Enqueue(action);
    }

    public void Dispose()
    {
        _disposed = true;
        if (_player is not null) _player.Changed -= PlayerAssigned;
        if (_developer is not null) _developer.CvarReassigned -= PlayerAssigned;
    }
}
