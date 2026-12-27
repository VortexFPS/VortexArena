using System;
using System.Collections.Generic;
using VortexArena.Common.Voting;

namespace VortexArena.Game.Menu;

/// <summary>Somebody who can be picked in "Call a vote". <paramref name="Value"/> is what the server is told.</summary>
public readonly record struct VotePlayer(string Value, string Name, int Team, bool Spectator);

/// <summary>
/// The running match's voting, as the menu sees it: what the server offers, the vote that is running, and the ways to
/// call one and to answer it. Both client stacks have one (<see cref="MenuCommand.Votes"/>).
/// </summary>
public interface IVoteSource
{
    /// <summary>The server's menu, or on a server that sends none this client's own (<see cref="VoteMenuBuilder.Fallback"/>).</summary>
    VoteMenu Menu { get; }
    VoteMenuState? State { get; }
    VoteStatus Vote { get; }

    /// <summary>The server's clock, which <see cref="State"/> and <see cref="Vote"/> count in.</summary>
    float Now { get; }
    IReadOnlyList<VotePlayer> Players { get; }
    IReadOnlyList<int> Teams { get; }

    /// <summary>Call the vote of a tile. False when nothing could be sent.</summary>
    bool Call(VoteTile tile, string value);

    /// <summary>"yes", "no", "abstain" or "stop".</summary>
    void Answer(string choice);
}

/// <summary>The menu for a server that sends none, made again only when the match it was made for has changed.</summary>
public sealed class FallbackVoteMenu
{
    private (string Map, string Mode, bool Teamplay, string Server) _for;
    private VoteMenu? _menu;

    public VoteMenu For(string map, string mode, bool teamplay, string server)
    {
        if (_menu is not null && _for == (map, mode, teamplay, server)) return _menu;
        _for = (map, mode, teamplay, server);
        // Which maps the server has is not known: the ones installed here that have the mode.
        IReadOnlyList<string> maps = MapList.ForGametype(mode);
        return _menu = VoteMenuBuilder.Fallback(teamplay, maps, server);
    }
}
