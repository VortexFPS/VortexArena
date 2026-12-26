using VortexArena.Common.Modding;

namespace VortexArena.Server.Modding;

/// <summary>
/// The network's end of the mod channel, implemented by the game host. The server library has no network of its
/// own; without a transport, messages to clients are not sent and none arrive.
/// </summary>
public interface IServerModTransport : IServerModChannel
{
    /// <summary>
    /// The next message that a client's mod sent, already limited in size and rate. False when none is waiting.
    /// </summary>
    bool TryReceive(out int peerId, out byte[] payload);
}
