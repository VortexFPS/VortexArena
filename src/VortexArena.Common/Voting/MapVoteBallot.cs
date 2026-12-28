using System;
using System.Collections.Generic;

namespace VortexArena.Common.Voting;

/// <summary>How the vote for the next map is decided (<c>sv_mapvote_style</c>).</summary>
public enum MapVoteStyle : byte
{
    /// <summary>All but the best few drop out part-way (the original rules).</summary>
    Runoff,
    /// <summary>One round; the most votes win.</summary>
    Plurality,
    /// <summary>As plurality, but a vote of a player and of a spectator count differently.</summary>
    Weighted,
    /// <summary>The teams ban maps in turn, then everyone votes on what is left.</summary>
    Veto,
}

public enum MapVoteKind : byte { Map, Again, Random, Abstain }

public enum MapVoteChoiceState : byte { Open, Banned, Removed }

/// <summary>Where a map vote stands. <c>Final</c>: the runoff has been held and the best few are left.</summary>
public enum MapVotePhase : byte { Vote, Final, Ban, Decided }

/// <summary>One thing on the ballot.</summary>
public sealed record MapVoteChoice
{
    /// <summary>The map, or the mode in a mode vote; empty for <see cref="MapVoteKind.Random"/> until it is drawn,
    /// and for <see cref="MapVoteKind.Abstain"/>.</summary>
    public string Name { get; init; } = "";
    /// <summary>The mode it would be played in; empty where there is no map, or none drawn yet.</summary>
    public string Mode { get; init; } = "";
    public MapVoteKind Kind { get; init; }
    public MapVoteChoiceState State { get; init; }
    public int Votes { get; init; }
    /// <summary>What the votes count together; the same as <see cref="Votes"/> unless the style is weighted.</summary>
    public float Weight { get; init; }
    public string Suggester { get; init; } = "";
    /// <summary>Who chose it, by network id; empty unless the server shows it.</summary>
    public IReadOnlyList<int> Voters { get; init; } = [];
}

/// <summary>The end-of-match vote as one player sees it.</summary>
public sealed record MapVoteBallot
{
    public const int MaxChoices = 24;

    public static readonly MapVoteBallot None = new();

    public bool Showing { get; init; }
    /// <summary>The vote is for a mode, not for a map.</summary>
    public bool Gametype { get; init; }
    /// <summary>Show the counts and descriptions of a mode vote (<c>sv_vote_gametype_detail</c>).</summary>
    public bool Detail { get; init; } = true;
    public MapVoteStyle Style { get; init; }
    public MapVotePhase Phase { get; init; }
    /// <summary>The team whose turn it is to ban, while <see cref="Phase"/> is <see cref="MapVotePhase.Ban"/>.</summary>
    public int Turn { get; init; }
    public float ServerTime { get; init; }
    /// <summary>When the vote, or this team's turn, ends; 0 = it has no end.</summary>
    public float EndTime { get; init; }
    /// <summary>When the runoff is held; 0 = there is none, or it has been.</summary>
    public float ReduceTime { get; init; }
    public int ReduceCount { get; init; }
    /// <summary>How many have chosen, of how many who can.</summary>
    public int Voted { get; init; }
    public int Voters { get; init; }
    /// <summary>This player's choice, or -1.</summary>
    public int Own { get; init; } = -1;
    /// <summary>Whether this player can choose now (in a ban turn only the team can).</summary>
    public bool CanChoose { get; init; } = true;
    /// <summary>The choice that won, or -1.</summary>
    public int Winner { get; init; } = -1;
    public IReadOnlyList<MapVoteChoice> Choices { get; init; } = [];
}
