using System.Reflection;
using System.Runtime.CompilerServices;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Modding;
using VortexArena.Engine.Simulation;

namespace VortexArena.Server.Modding;

/// <summary>
/// The server mods of one world: loads them as the world boots, hands them the messages of their client halves,
/// and unloads them when the world shuts down. A world without server mods has no manager.
///
/// Mods subscribe to the game's hook chains, so nothing here runs per frame except <see cref="PumpMessages"/>.
/// A mod that cannot be loaded is reported and left out; it never keeps the server from starting.
/// </summary>
public sealed class ServerModManager : IServerModChannel, IDisposable
{
    /// <summary>The cvar naming the assemblies to load.</summary>
    public const string AssemblyCvar = "sv_mod_server_assembly";
    public const string AssemblyCvarHelp =
        "semicolon-separated paths of server mods (C# .dll) to load at map start; they run with all rights of the server process; empty = none";

    private readonly GameWorld _world;
    private readonly List<ServerModHost> _hosts = new();
    private readonly List<ServerModLoadContext> _contexts = new();
    // Shared by the simulation thread and, for a physics hook, by the main thread's movement prediction.
    private readonly List<string> _errors = new();
    private IServerModTransport? _transport;
    private bool _disposed;

    /// <param name="world">The world the mods act on.</param>
    /// <param name="operatorCvars">The cvars of the server console, when the world has a store of its own.</param>
    public ServerModManager(GameWorld world, CvarService? operatorCvars = null)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        OperatorCvars = operatorCvars;
    }

    internal CvarService? OperatorCvars { get; }

    /// <summary>The loaded mods, in load order.</summary>
    public IReadOnlyList<ServerModHost> Mods => _hosts;

    /// <summary>Everything that went wrong so far, as it was written to the log.</summary>
    public IReadOnlyList<string> Errors
    {
        get { lock (_errors) return _errors.ToArray(); }
    }

    /// <summary>Loads each path of a semicolon-separated list. Returns how many mods that added.</summary>
    public int LoadAssemblies(string paths)
    {
        int before = _hosts.Count;
        foreach (string path in SplitPaths(paths)) LoadAssembly(path);
        return _hosts.Count - before;
    }

    internal static string[] SplitPaths(string paths) =>
        paths.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Loads one mod assembly: registers its weapons, monsters and other content, then creates and loads each
    /// <see cref="IVortexServerMod"/> in it. False when no mod came out of it; <see cref="Errors"/> says why.
    /// </summary>
    public bool LoadAssembly(string path)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ServerModLoadContext? context = null;
        Assembly? assembly = null;
        List<IVortexServerMod> mods;
        try
        {
            string full = Path.GetFullPath(path);
            if (_contexts.Any(c => string.Equals(c.AssemblyPath, full, StringComparison.Ordinal)))
            {
                ReportError($"server mod '{path}' is listed twice; loading it once");
                return false;
            }
            if (!File.Exists(full))
            {
                ReportError($"server mod '{path}' does not exist (looked for {full})");
                return false;
            }
            context = new ServerModLoadContext(full);
            assembly = context.LoadMod();
            mods = CreateMods(assembly, path);
            if (mods.Count == 0) return false;

            ModAssemblyResult content = GameRegistries.RegisterModAssembly(assembly);
            foreach (string problem in content.Problems) ReportError($"server mod '{path}': {problem}");
            if (mods.Count(mod => LoadMod(mod, assembly, Path.GetDirectoryName(full))) == 0) return false;
            if (content.Registered > 0) Log($"{Path.GetFileName(path)} registered {content.Registered} weapons, items, monsters or other content", false);
            _contexts.Add(context);
            return true;
        }
        catch (Exception e)
        {
            ReportError($"server mod '{path}' cannot be loaded: {e.GetType().Name}: {e.Message}");
            return false;
        }
        finally
        {
            if (context is not null && !_contexts.Contains(context))
            {
                try
                {
                    if (assembly is not null)
                    {
                        for (int i = _hosts.Count - 1; i >= 0; i--)
                        {
                            if (_hosts[i].ContentAssembly != assembly) continue;
                            _hosts[i].Unload();
                            _hosts.RemoveAt(i);
                        }
                        GameRegistries.UnregisterModAssembly(assembly);
                    }
                }
                catch (Exception e) { ReportError($"server mod '{path}' rollback failed: {e.Message}"); }
                finally { context.Unload(); }
            }
        }
    }

    /// <summary>
    /// Loads a mod that is part of the host program, for tests and for servers built around one mod. Its
    /// <c>[Weapon]</c> and other content is not looked for; see <see cref="GameRegistries.RegisterModAssembly"/>.
    /// </summary>
    public bool LoadInProcess(IVortexServerMod mod)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return LoadMod(mod, content: null, directory: null);
    }

    private List<IVortexServerMod> CreateMods(Assembly assembly, string path)
    {
        Type[] types = assembly.GetExportedTypes()
            .Where(static t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
                               && typeof(IVortexServerMod).IsAssignableFrom(t))
            .OrderBy(static t => t.FullName, StringComparer.Ordinal).ToArray();
        if (types.Length == 0)
            ReportError($"server mod '{path}' has no public class that implements {nameof(IVortexServerMod)}");

        List<IVortexServerMod> mods = new();
        foreach (Type type in types)
        {
            try { mods.Add((IVortexServerMod)Activator.CreateInstance(type)!); }
            catch (Exception e)
            {
                Exception cause = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
                ReportError($"server mod '{path}': cannot create {type.FullName}: {cause.GetType().Name}: {cause.Message}");
            }
        }
        return mods;
    }

    private bool LoadMod(IVortexServerMod mod, Assembly? content, string? directory)
    {
        string id, name, version, author, description;
        try
        {
            id = mod.Id;
            description = mod.Description;
            name = mod.Name;
            version = mod.Version;
            author = mod.Author;
        }
        catch (Exception e)
        {
            ReportError($"server mod {mod.GetType().FullName} cannot describe itself: {e.GetType().Name}: {e.Message}");
            return false;
        }
        if (string.IsNullOrWhiteSpace(id))
        {
            ReportError($"server mod {mod.GetType().FullName} has no Id");
            return false;
        }
        if (_hosts.Any(h => string.Equals(h.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            ReportError($"a server mod with the id '{id}' is loaded already; leaving out {mod.GetType().FullName}");
            return false;
        }

        ServerModHost host = new(this, _world, mod, id, content, directory)
        {
            Name = name, Version = version, Author = author, Description = description,
        };
        if (!host.Load()) return false;
        _hosts.Add(host);
        Log($"loaded '{id}': {name} {version} by {author}", false);
        return true;
    }

    /// <summary>The map's entities are in place and the server's commands exist.</summary>
    internal void MapStart(string mapName)
    {
        foreach (ServerModHost host in _hosts)
        {
            // Such a command can never arrive: a client that sends an administrator's verb is turned away first.
            foreach ((string name, _) in host.ClientCommands)
                if (_world.Commands.Has(name))
                    ReportError($"[{host.Id}] players cannot use the command '{name}': the server console has one of that name");
        }
        _world.Commands.Register("servermods", "servermods — list the loaded server mods and their commands", PrintMods);
        foreach (ServerModHost host in _hosts) host.MapStart(mapName);
    }

    private bool PrintMods(CommandContext ctx)
    {
        foreach (ServerModHost host in _hosts)
        {
            ctx.Print($"{host.Id}: {host.Name} {host.Version} by {host.Author} - {host.Description}");
            foreach ((string name, string help) in host.ClientCommands)
                ctx.Print($"  cmd {name}{(help.Length > 0 ? " - " + help : "")}");
        }
        return true;
    }

    // ---- messages to and from the client halves ----

    /// <summary>Connects the mods to the network, or with null disconnects them.</summary>
    public void AttachTransport(IServerModTransport? transport) => _transport = transport;

    /// <summary>
    /// Hands the messages that arrived from clients to every mod. The host calls this once per server step, on
    /// the thread that runs the world.
    /// </summary>
    public void PumpMessages()
    {
        if (_transport is null) return;
        while (_transport is { } transport && transport.TryReceive(out int peerId, out byte[] payload))
            foreach (ServerModHost host in _hosts)
                host.ClientMessage(peerId, payload);
    }

    public bool SendToClient(int peerId, int eventId, ReadOnlySpan<byte> payload) =>
        _transport is { } transport && eventId >= 0 && transport.SendToClient(peerId, eventId, payload);

    public int BroadcastToClients(int eventId, ReadOnlySpan<byte> payload) =>
        _transport is { } transport && eventId >= 0 ? transport.BroadcastToClients(eventId, payload) : 0;

    // ---- reporting ----

    internal void ReportError(string message)
    {
        lock (_errors) _errors.Add(message);
        Log(message, warning: true);
    }

    internal void Log(string message, bool warning)
    {
        if (warning) VortexArena.Common.Diagnostics.Log.Warn("[server mods] " + message);
        else VortexArena.Common.Diagnostics.Log.Info("[server mods] " + message);
    }

    /// <summary>
    /// Unloads every mod, the last one first: its OnUnload, then its hooks, spawners and commands, then its
    /// registered content, and last the assembly itself. .NET frees that once nothing refers to it any more, which
    /// is when the next match has taken over from this world.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnloadHosts();
        _transport = null;
        foreach (ServerModLoadContext context in _contexts) context.Unload();
        _contexts.Clear();
    }

    // Apart from Dispose, so that no local of a stack frame keeps a mod's objects alive past it.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void UnloadHosts()
    {
        for (int i = _hosts.Count - 1; i >= 0; i--) _hosts[i].Unload();
        foreach (Assembly content in _hosts.Select(static h => h.ContentAssembly).OfType<Assembly>().Distinct().ToArray())
            GameRegistries.UnregisterModAssembly(content);
        _hosts.Clear();
    }
}
