using System.Collections.Generic;
using System.Globalization;
using VortexArena.Common.Voting;
using VortexArena.Game.Menu;

namespace VortexArena.Game.Net;

public partial class NetGame
{
    private VoteLink? _votes;

    /// <summary>This match's voting, for the menu. Null until the server has let the player in, and in a recording.</summary>
    public IVoteSource? Votes => _client is { Accepted: true } && !IsReplay ? _votes ??= new VoteLink(this) : null;

    private sealed class VoteLink(NetGame game) : IVoteSource
    {
        private readonly FallbackVoteMenu _fallback = new();

        public VoteMenu Menu
        {
            get
            {
                if (game._client?.VoteMenu is { } menu) return menu;
                (string map, string mode, string server) = game.MatchInfo;
                return _fallback.For(map, mode, game.IsTeamplay, server);
            }
        }

        public VoteMenuState? State => game._client is { VoteMenu: not null } client ? client.VoteMenuState : null;
        public VoteStatus Vote => game._client?.Vote ?? VoteStatus.None;
        public float Now => game._client?.LatestServerTime ?? 0f;

        public IReadOnlyList<VotePlayer> Players
        {
            get
            {
                var players = new List<VotePlayer>();
                // A server with a menu is told the player's network id; in a typed vote only the name says who it is.
                bool byId = game._client?.VoteMenu is not null;
                if (game._client?.LatestScoreboard is { } board)
                    foreach (var row in board.Rows)
                        if (row.Name.Length > 0)
                            players.Add(new VotePlayer(byId ? row.NetId.ToString(CultureInfo.InvariantCulture) : row.Name, row.Name, row.Team, row.IsSpectator));
                return players;
            }
        }

        public IReadOnlyList<int> Teams
        {
            get
            {
                var teams = new List<int>();
                if (game.IsTeamplay && game._client?.LatestScoreboard is { } board)
                    foreach ((int team, _) in board.Teams) teams.Add(team);
                return teams;
            }
        }

        // Straight to the server, also in a game hosted here: a vote is the player's, never the server console's.
        public bool Call(VoteTile tile, string value)
        {
            if (game._client is not { } client) return false;
            if (client.VoteMenu is { } menu)
            {
                client.SendVoteMenuCall(new VoteMenuCall(menu.Revision, tile.Id, value));
                return true;
            }
            if (VoteBoard.FallbackCommand(tile, value) is not { } line) return false;
            client.SendStringCommand(line);
            return true;
        }

        public void Answer(string choice) => game._client?.SendStringCommand("vote " + choice);
    }
}
