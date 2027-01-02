using System.Collections.Generic;
using VortexArena.Common.Framework;
using VortexArena.Common.Physics;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>
/// Makes the other players solid in the world a remote client predicts its own movement in, when the server has
/// <c>sv_player_softcollision 0</c>. Without them the client walks through a player the server stops it at, and every
/// snapshot pulls it back. They stand where the newest snapshot has them. With soft collision on, players never
/// block movement, so nobody is placed.
/// </summary>
public sealed class RemotePlayerCollision(IEntityService entities, Entity mover)
{
    private readonly RemotePlayerStandIns _others = new(entities);

    /// <summary>Whether anybody is in the world now.</summary>
    public bool Any { get; private set; }

    /// <summary>Follow a snapshot. <paramref name="playing"/> is false for a spectator, who passes through players.
    /// Returns true when somebody is or was solid, so commands that run again may end elsewhere.</summary>
    public bool Sync(IReadOnlyDictionary<int, NetEntityState> states, int ownId, bool playing)
    {
        bool had = Any;
        bool solid = playing && !MovementParameters.Resolve(mover, predicted: true).PlayerSoftCollision;
        if (!solid && !had)
            return false;
        Any = false;
        _others.Begin();
        if (solid)
            foreach (var (id, state) in states)
            {
                // A corpse does not block movement. An invisible player does.
                if (id == ownId || state.Kind != NetEntityKind.Player || (state.Flags & NetEntityFlags.Dead) != 0)
                    continue;
                _others.Place(id, in state, state.Origin);
                Any = true;
            }
        _others.End();
        return had || Any;
    }

    /// <summary>The solid body of the player with this network id, or null.</summary>
    public Entity? Of(int id) => _others.Of(id);
}
