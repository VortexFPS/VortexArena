using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;

namespace VortexArena.Common.Modding;

/// <summary>Messages from a server mod to the client mod that the server offers to its players.</summary>
public interface IServerModChannel
{
    /// <summary>
    /// Sends one message to one client, where it arrives as <c>mod_event(eventId, payload)</c>. False when it
    /// was not sent: no such peer, its client mod is not running (yet), or the message is too large or the
    /// client's queue is full. Event ids below 0 are reserved.
    /// </summary>
    bool SendToClient(int peerId, int eventId, ReadOnlySpan<byte> payload);

    /// <summary>Sends one message to every client whose client mod is running. Returns how many got it.</summary>
    int BroadcastToClients(int eventId, ReadOnlySpan<byte> payload);
}

/// <summary>
/// What the server gives a mod in <see cref="IVortexServerMod.OnLoad"/>. Everything registered here belongs to
/// the mod: the server takes it back when the mod unloads, and a handler that throws is logged and treated as
/// if it had not handled the event.
/// </summary>
public interface IServerModContext
{
    /// <summary>The folder the mod's <c>.dll</c> is in, for its own data files; null for a mod built into the host.</summary>
    string? ModDirectory { get; }

    /// <summary>The way to the clients' side of the mod.</summary>
    IServerModChannel Channel { get; }

    /// <summary>The cvars of this server.</summary>
    ICvarService Cvars { get; }

    /// <summary>
    /// Takes over a map classname. The handler gets the entity with its map fields applied and returns true when
    /// it dealt with it, or false to leave it to the next mod and then to the built-in spawn function. Mods are
    /// asked in the order they were loaded. A second call for a classname replaces this mod's first handler.
    /// The letter case of the classname does not matter.
    /// </summary>
    void RegisterMapEntitySpawner(string classname, Func<MapEntitySpawnContext, bool> handler);

    /// <summary>
    /// Adds a console command that players can use as <c>cmd &lt;name&gt;</c>. The handler returns true when it
    /// carried the command out. Throws <see cref="ArgumentException"/> when the name is not a single word, or is
    /// already a command of the game; to see built-in commands too, use <see cref="GameHooks.ClientCommand"/>.
    /// </summary>
    void RegisterClientCommand(string name, Func<ClientCommandContext, bool> handler, string help = "");

    /// <summary>
    /// Handles an impulse number, for instance one bound to a key with <c>bind g "impulse 200"</c>. The handler
    /// returns true when it used the impulse, and the built-in meaning is then skipped.
    /// </summary>
    void RegisterImpulse(int impulse, Func<Player, bool> handler);

    /// <summary>
    /// Declares a cvar with its default. A value the operator already set, in the console, a config file or on
    /// the command line, is kept and applies. Only in <see cref="IVortexServerMod.OnLoad"/>.
    /// </summary>
    void RegisterCvar(string name, string defaultValue, string help = "", CvarFlags flags = CvarFlags.None);

    /// <summary>
    /// Subscribes to any hook chain of the game, from <see cref="GameHooks"/> or <see cref="MutatorHooks"/>.
    /// Prefer this to <see cref="HookChain{TArgs}.Add"/>, which neither catches exceptions nor unsubscribes.
    /// When the handler throws, its changes to the args are dropped.
    /// </summary>
    void AddHook<TArgs>(HookChain<TArgs> chain, HookHandler<TArgs> handler, HookOrder order = HookOrder.Any)
        where TArgs : struct;

    /// <summary>The peer id to address a player by, or -1 for a bot or a player without a connection.</summary>
    int PeerIdOf(Player player);

    /// <summary>The player behind a peer id, or null.</summary>
    Player? PlayerOf(int peerId);

    /// <summary>
    /// Runs a line in the server console with full rights (<c>endmatch</c>, <c>set …</c>) and returns its output.
    /// Works from <see cref="IVortexServerMod.OnMapStart"/> on. Never pass on text that came from a client.
    /// </summary>
    string ServerCommand(string line);

    /// <summary>Ask the match recorder to mark a moment for this player, subject to the server policy.</summary>
    string Bookmark(Player player) => "No recording host.";

    void LogInfo(string message);
    void LogWarning(string message);
}
