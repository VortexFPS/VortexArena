using VortexArena.Common.Gameplay;
using VortexArena.Common.Voting;

namespace VortexArena.Server;

/// <summary>The <c>sv_mapvote_*</c> settings: what they add to the vote for the next map.</summary>
public sealed partial class GameWorld
{
    /// <summary><c>sv_mapvote_pairs</c>: the maps and modes to vote on together, without those that cannot be played.</summary>
    private List<(string Map, string Mode)> MapVotePairs()
    {
        var pairs = new List<(string, string)>();
        foreach (string pair in Cvars.String("sv_mapvote_pairs").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = pair.IndexOf(':');
            if (colon <= 0 || colon == pair.Length - 1) continue;
            string map = pair[..colon], mode = pair[(colon + 1)..].ToLowerInvariant();
            if (VotedModeType(mode) is { } type && Rotation.MapExists(map) && Rotation.CanListMap(map)
                && CanPlay(map, type) && !pairs.Contains((map, mode)))
                pairs.Add((map, mode));
        }
        return pairs;
    }

    internal static MapVoteStyle MapVoteStyleSetting() => Cvars.String("sv_mapvote_style").Trim().ToLowerInvariant() switch
    {
        "plurality" => MapVoteStyle.Plurality,
        "weighted" => MapVoteStyle.Weighted,
        "veto" => MapVoteStyle.Veto,
        _ => MapVoteStyle.Runoff,
    };

    private MapVoteOptions MapVoteSettings(List<(string Map, string Mode)> pairs)
    {
        float players = MathF.Max(Cvars.FloatOr("sv_mapvote_weight_players", 1f), 0f);
        float spectators = MathF.Max(Cvars.FloatOr("sv_mapvote_weight_spectators", 0.5f), 0f);
        float Weight(object voter) => voter is Player p && Voting.IsPlayer(p) ? players : spectators;
        IEnumerable<Player> Voters() => Clients.Players.Where(p => !p.IsBot);
        // With bots about, a team nobody can vote for has no turn: TeamSize counts people only.
        return new MapVoteOptions
        {
            Style = MapVoteStyleSetting(),
            Again = Cvars.Bool("sv_mapvote_again") && MapName.Length > 0 && Rotation.MapExists(MapName) && CanPlay(MapName, CatalogGametype) ? MapName : "",
            Random = Cvars.Bool("sv_mapvote_random") ? () => DrawMap(pairs) : null,
            Pairs = pairs,
            WeightOf = Weight,
            TotalWeight = () => Voters().Sum(p => Weight(p)),
            Teams = Teamplay.IsTeamGame ? Teamplay.ActiveTeams.ToArray() : [],
            TeamSize = team => Voters().Count(p => Voting.IsPlayer(p) && (int)p.Team == team),
            TeamOf = voter => voter is Player p && Voting.IsPlayer(p) ? (int)p.Team : 0,
            Bans = Cvars.Int("sv_mapvote_veto_bans"),
            BanSeconds = Cvars.FloatOr("sv_mapvote_veto_time", 10f),
        };
    }

    /// <summary>The map for "Random map": any the server can play next, and not one a team banned.</summary>
    private (string Map, string Mode) DrawMap(List<(string Map, string Mode)> pairs)
    {
        bool Banned(string map, string mode) => MapVote.Candidates.Any(c => c.Banned && c.Mode == mode && c.MapName.Equals(map, StringComparison.OrdinalIgnoreCase));
        List<(string Map, string Mode)> maps = pairs.Count > 0
            ? pairs.Where(p => !Banned(p.Map, p.Mode)).ToList()
            : Rotation.Buffer.Where(m => !m.Equals(MapName, StringComparison.OrdinalIgnoreCase) && !MapRotation.IsRecent(m)
                && Rotation.MapExists(m) && Rotation.MapSupportsGametype(m) && !Banned(m, "")).Distinct().Select(m => (m, "")).ToList();
        if (maps.Count > 0) return maps[_mapDraw.Next(maps.Count)];
        // Everything was played lately: one from the ballot.
        MapVoteCandidate? open = MapVote.Candidates.FirstOrDefault(c => c.Kind == MapVoteKind.Map && c.Available);
        return open is null ? (MapName, "") : (open.MapName, open.Mode);
    }

    private readonly Random _mapDraw = new();

    /// <summary>The end-of-match ballot as this player sees it, or <see cref="MapVoteBallot.None"/> when there is no vote.</summary>
    /// <param name="netId">The ids the clients know players by; null leaves out who voted for what.</param>
    public MapVoteBallot MapVoteFor(Player viewer, Func<Player, int>? netId)
    {
        MapVoting vote = MapVote;
        // Shown while it runs, and while the winner is held up before the map changes.
        if (!vote.Running && !(vote.Finished && vote.WinningMap.Length > 0)) return MapVoteBallot.None;

        var voters = new List<int>[vote.Candidates.Count];
        if (netId is not null && Cvars.Bool("sv_mapvote_show_voters"))
            foreach ((object voter, int choice) in vote.Ballots())
                if (voter is Player p && netId(p) is > 0 and var id)
                    (voters[choice] ??= []).Add(id);

        // A map without a mode of its own is played in the mode of the match, or the one that was just voted for.
        string ModeOf(MapVoteCandidate c, int i)
        {
            string mode = c.Kind == MapVoteKind.Random && vote.WinnerIndex == i ? vote.WinningMode : c.Mode;
            bool map = c.Kind is MapVoteKind.Map or MapVoteKind.Again || (c.Kind == MapVoteKind.Random && vote.WinnerIndex == i);
            return mode.Length > 0 || vote.IsGametypeVote || !map ? mode : CatalogGametype;
        }

        var choices = new List<MapVoteChoice>(vote.Candidates.Count);
        for (int i = 0; i < vote.Candidates.Count; i++)
        {
            MapVoteCandidate c = vote.Candidates[i];
            bool weighed = vote.Style == MapVoteStyle.Weighted;
            int votes = c.IsAbstain ? vote.BallotsCast - vote.VotesCast : c.Votes;
            choices.Add(new MapVoteChoice
            {
                Name = c.Kind == MapVoteKind.Random && vote.WinnerIndex == i ? vote.WinningMap : c.MapName,
                Mode = ModeOf(c, i),
                Kind = c.Kind, State = c.State, Votes = votes, Weight = weighed ? c.Weight : votes,
                Suggester = c.Suggester, Voters = (IReadOnlyList<int>?)voters[i] ?? [],
            });
        }
        return new MapVoteBallot
        {
            Showing = true, Gametype = vote.IsGametypeVote,
            Detail = !vote.IsGametypeVote || Cvars.FloatOr("sv_vote_gametype_detail", 1f) != 0f,
            Style = vote.Style, Phase = vote.Phase, Turn = vote.BanTeam,
            ServerTime = Time, EndTime = vote.Timeout, ReduceTime = vote.ReduceTime, ReduceCount = vote.ReduceCount,
            Voted = vote.BallotsCast, Voters = vote.CanChooseCount,
            Own = vote.BallotSelectionOf(viewer), CanChoose = vote.CanChoose(viewer), Winner = vote.WinnerIndex, Choices = choices,
        };
    }
}
