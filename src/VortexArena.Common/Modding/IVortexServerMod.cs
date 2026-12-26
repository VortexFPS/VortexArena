namespace VortexArena.Common.Modding;

/// <summary>
/// A server mod: a C# class library that a Vortex Arena server loads at map start and that changes the game
/// from the inside, without changes to the engine. Name its <c>.dll</c> in the server's
/// <c>sv_mod_server_assembly</c> cvar; the server creates every public, non-abstract class in it that
/// implements this interface and has a parameterless constructor.
///
/// This is not the sandboxed client mod of <c>docs/MODDING.md</c>. A server mod runs as native code with all
/// the rights of the server process, so it is for the server's operator to choose, never for a client to send.
/// The two work together: <see cref="IServerModContext.Channel"/> talks to the client mod the server offers.
///
/// A new instance is made for each map. All calls come from the simulation thread. An exception out of any of
/// them is logged and the server plays on, except in <see cref="OnLoad"/>, where it leaves the mod out.
/// </summary>
public interface IVortexServerMod
{
    /// <summary>A short, stable identifier such as <c>smb-quake</c>. Two mods with one id cannot both load.</summary>
    string Id { get; }
    string Name { get; }
    string Version { get; }
    string Description { get; }
    string Author { get; }

    /// <summary>
    /// The mod was loaded. Its <c>[Weapon]</c>, <c>[Monster]</c>, … classes are registered already; register
    /// hooks, spawners, commands and cvars here. The map's entities do not exist yet.
    /// </summary>
    void OnLoad(IServerModContext ctx);

    /// <summary>The map's entities have spawned and the match is about to start.</summary>
    void OnMapStart(string mapName);

    /// <summary>Once per server frame. <paramref name="dt"/> is the frame's length in seconds.</summary>
    void OnServerTick(float dt);

    /// <summary>
    /// The client mod of a player called <c>send_to_server</c>. The sender chooses the bytes, so check them like
    /// any network input. The span is only valid during the call.
    /// </summary>
    void OnClientMessage(int peerId, ReadOnlySpan<byte> payload);

    /// <summary>
    /// The map is ending or the server is stopping. Everything registered through the context is removed by the
    /// server afterwards; release only what the mod holds beyond that (files, threads, static events).
    /// </summary>
    void OnUnload();
}
