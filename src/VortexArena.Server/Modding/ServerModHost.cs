using System.Reflection;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Modding;
using VortexArena.Common.Services;
using VortexArena.Engine.Simulation;

namespace VortexArena.Server.Modding;

/// <summary>
/// One loaded mod: the context handed to it, everything it registered through that context, and the guard
/// around each call into its code.
/// </summary>
public sealed class ServerModHost : IServerModContext
{
    /// <summary>How often one failing entry point is logged before it goes quiet; a tick runs 60 times a second.</summary>
    private const int MaxReportsPerEntryPoint = 5;

    private readonly ServerModManager _manager;
    private readonly GameWorld _world;
    private readonly List<Action> _removeHooks = new();
    private readonly Dictionary<string, Func<MapEntitySpawnContext, bool>> _spawners = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Func<ClientCommandContext, bool> Handler, string Help)> _commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Func<Player, bool>> _impulses = new();
    // Behind a lock: movement prediction can run a physics hook on the main thread during a server frame.
    private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);
    private volatile bool _unloaded;
    private bool _loading;

    internal ServerModHost(ServerModManager manager, GameWorld world, IVortexServerMod mod, string id, Assembly? content,
        string? directory)
    {
        _manager = manager;
        _world = world;
        Mod = mod;
        Id = id;
        ContentAssembly = content;
        ModDirectory = directory;
    }

    public IVortexServerMod Mod { get; }
    public string Id { get; }
    internal string Name { get; init; } = "";
    internal string Version { get; init; } = "";
    internal string Author { get; init; } = "";
    internal string Description { get; init; } = "";
    public string? ModDirectory { get; }
    public IServerModChannel Channel => _manager;
    public ICvarService Cvars => _world.Services.Cvars;

    /// <summary>The assembly whose content was registered for this mod; null for a mod built into the host.</summary>
    internal Assembly? ContentAssembly { get; }

    /// <summary>The client commands of this mod with their help texts.</summary>
    public IEnumerable<(string Name, string Help)> ClientCommands => _commands.Select(static c => (c.Key, c.Value.Help));

    /// <summary>Runs OnLoad. False, with everything it registered taken back, when that throws.</summary>
    internal bool Load()
    {
        AddHook(GameHooks.ServerTick, (ref GameHooks.ServerTickArgs a) => { Mod.OnServerTick(a.Dt); return false; });
        _loading = true;
        bool loaded = Guard(nameof(IVortexServerMod.OnLoad), () => Mod.OnLoad(this));
        _loading = false;
        if (!loaded) Unload();
        return loaded;
    }

    internal void MapStart(string mapName) => Guard(nameof(IVortexServerMod.OnMapStart), () => Mod.OnMapStart(mapName));

    internal void ClientMessage(int peerId, byte[] payload) =>
        Guard(nameof(IVortexServerMod.OnClientMessage), () => Mod.OnClientMessage(peerId, payload));

    internal void Unload()
    {
        if (_unloaded) return;
        Guard(nameof(IVortexServerMod.OnUnload), Mod.OnUnload);
        _unloaded = true;
        for (int i = _removeHooks.Count - 1; i >= 0; i--) _removeHooks[i]();
        _removeHooks.Clear();
        _spawners.Clear();
        _commands.Clear();
        _impulses.Clear();
    }

    public void RegisterMapEntitySpawner(string classname, Func<MapEntitySpawnContext, bool> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(classname);
        ArgumentNullException.ThrowIfNull(handler);
        if (_spawners.Count == 0) AddHook<GameHooks.MapEntitySpawnArgs>(GameHooks.MapEntitySpawn, OnMapEntitySpawn);
        _spawners[classname] = handler;
    }

    private bool OnMapEntitySpawn(ref GameHooks.MapEntitySpawnArgs a)
    {
        if (a.Handled || !_spawners.TryGetValue(a.ClassName, out Func<MapEntitySpawnContext, bool>? spawn)) return false;
        MapEntitySpawnContext ctx = new(a.ClassName, a.Origin, a.Angles, a.Fields, a.SpawnedEntity);
        if (!spawn(ctx)) return false;
        a.SpawnedEntity = ctx.Entity;
        a.Handled = true;
        return true;
    }

    public void RegisterClientCommand(string name, Func<ClientCommandContext, bool> handler, string help = "")
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (string.IsNullOrEmpty(name) || name.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '"' or ';'))
            throw new ArgumentException($"'{name}' cannot be a command name", nameof(name));
        if (ClientCommandRegistry.IsClientCallable(name))
            throw new ArgumentException($"'{name}' is already a command of the game", nameof(name));
        if (_commands.Count == 0) AddHook<GameHooks.ClientCommandArgs>(GameHooks.ClientCommand, OnClientCommand);
        _commands[name] = (handler, help);
    }

    private bool OnClientCommand(ref GameHooks.ClientCommandArgs a)
    {
        if (a.Handled || !_commands.TryGetValue(a.Command, out var command)) return false;
        a.Handled = command.Handler(new ClientCommandContext(a.PeerId, a.Player, a.Command, a.Args, a.RawArgs, a.Reply));
        return a.Handled;
    }

    public void RegisterImpulse(int impulse, Func<Player, bool> handler)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(impulse);
        ArgumentNullException.ThrowIfNull(handler);
        if (_impulses.Count == 0) AddHook<GameHooks.PlayerImpulseArgs>(GameHooks.PlayerImpulse, OnImpulse);
        _impulses[impulse] = handler;
    }

    private bool OnImpulse(ref GameHooks.PlayerImpulseArgs a)
    {
        if (a.Handled || !_impulses.TryGetValue(a.Impulse, out Func<Player, bool>? handler)) return false;
        a.Handled = handler(a.Player);
        return a.Handled;
    }

    public void RegisterCvar(string name, string defaultValue, string help = "", CvarFlags flags = CvarFlags.None)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // Later, the server may be running on its own thread, and the operator's store belongs to the main one.
        if (!_loading) throw new InvalidOperationException("cvars can only be registered in OnLoad");

        CvarService world = _world.Services.CvarsImpl;
        world.Register(name, defaultValue, flags, help);
        if (_manager.OperatorCvars is not { } console || ReferenceEquals(console, world)) return;
        // The match has its own cvar store. Declare the cvar in the console's as well, so that the operator can
        // find and change it, and take over what a config file has set there already.
        console.Register(name, defaultValue, flags, help);
        string value = console.GetString(name);
        if (value != world.GetString(name)) world.Set(name, value);
    }

    public void AddHook<TArgs>(HookChain<TArgs> chain, HookHandler<TArgs> handler, HookOrder order = HookOrder.Any)
        where TArgs : struct
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_unloaded, this);
        bool Guarded(ref TArgs args)
        {
            if (_unloaded) return false;
            TArgs before = args;
            try { return handler(ref args); }
            catch (Exception e)
            {
                args = before;
                ReportFailure(typeof(TArgs).Name.Replace("Args", " hook"), e);
                return false;
            }
        }
        HookHandler<TArgs> guarded = Guarded;
        chain.Add(guarded, order);
        _removeHooks.Add(() => chain.Remove(guarded));
    }

    public int PeerIdOf(Player player) => _world.PeerIdOf(player);

    public Player? PlayerOf(int peerId)
    {
        if (peerId < 0) return null;
        foreach (Player player in _world.Clients.Players)
            if (_world.PeerIdOf(player) == peerId) return player;
        return null;
    }

    public string Bookmark(Player player) => _world.Commands.BookmarkFor(player);

    public string ServerCommand(string line) =>
        _world.Commands is { } commands
            ? commands.Execute(line).Output
            : throw new InvalidOperationException("server commands are not available before OnMapStart");

    public void LogInfo(string message) => _manager.Log($"[{Id}] {message}", warning: false);
    public void LogWarning(string message) => _manager.Log($"[{Id}] {message}", warning: true);

    private bool Guard(string entryPoint, Action call)
    {
        try
        {
            call();
            return true;
        }
        catch (Exception e)
        {
            ReportFailure(entryPoint, e);
            return false;
        }
    }

    private void ReportFailure(string entryPoint, Exception e)
    {
        int count;
        lock (_failures)
        {
            count = _failures.GetValueOrDefault(entryPoint) + 1;
            _failures[entryPoint] = count;
        }
        if (count > MaxReportsPerEntryPoint) return;
        string quiet = count == MaxReportsPerEntryPoint ? " (further failures here are not logged)" : "";
        _manager.ReportError($"[{Id}] {entryPoint} failed{quiet}: {e}");
    }
}
