using System;
using System.Collections.Generic;
using System.Linq;
using VortexArena.Common.Gameplay;

namespace VortexArena.Common.Menu;

/// <summary>One row of the running match's scoreboard, as either client stack knows it.</summary>
/// <param name="PingMs">-1 when not known (a bot, or a server that does not say).</param>
public readonly record struct MatchPlayer(string Name, int Team, bool Spectator, int Score, int PingMs, bool Local = false);

/// <summary>One team of the running match.</summary>
/// <param name="Players">Everyone on it, bots and the local player included.</param>
/// <param name="Score">Null when the score is not known.</param>
/// <param name="PingMs">The average over the players whose ping is known, -1 when none is.</param>
/// <param name="Top">Its best players, best first.</param>
/// <param name="Joinable">False when the server said that this team takes nobody.</param>
public sealed record MatchTeam(int Id, int Players, int? Score, int PingMs, IReadOnlyList<string> Top, bool Joinable = true);

/// <summary>
/// The running match as the menus show it: the match bar over the main menu and the team selection screen read this, and
/// both client stacks (native and legacy) fill it in. What a stack does not know keeps its default and is not shown.
/// </summary>
public sealed record MatchSnapshot
{
    public string Map { get; init; } = "";
    public string Gametype { get; init; } = "";
    public string Server { get; init; } = "";

    /// <summary>What the match clock shows, in seconds; negative when there is none.</summary>
    public float ClockSeconds { get; init; } = -1f;

    public bool Teamplay { get; init; }
    public bool Warmup { get; init; }
    public bool Spectating { get; init; }
    public bool Recording { get; init; }

    /// <summary>The teams of the mode in their fixed order: red, blue, yellow, pink.</summary>
    public IReadOnlyList<MatchTeam> Teams { get; init; } = [];
    public int Players { get; init; }
    public int Watchers { get; init; }

    /// <summary>The team the local player plays on, 0 while watching or without one.</summary>
    public int LocalTeam { get; init; }

    /// <summary>Whom the local player is watching; empty while playing or flying free.</summary>
    public string Watching { get; init; } = "";

    /// <summary>An admin locked the teams. Only a host's own client knows; elsewhere the server refuses the pick itself.</summary>
    public bool TeamsLocked { get; init; }

    /// <summary>The server refuses a pick that makes the teams uneven. Null when this client cannot know.</summary>
    public bool? KeepsBalance { get; init; }

    /// <summary>The most players the match takes; 0 when there is no limit or it is not known.</summary>
    public int PlayerLimit { get; init; }

    /// <summary>The bit of a team in <c>_teams_available</c>: 1 red, 2 blue, 4 yellow, 8 pink.</summary>
    public static int Bit(int team) => team switch
    {
        Common.Gameplay.Teams.Red => 1,
        Common.Gameplay.Teams.Blue => 2,
        Common.Gameplay.Teams.Yellow => 4,
        Common.Gameplay.Teams.Pink => 8,
        _ => 0,
    };

    /// <summary>The teams of this match as such a bitmask, those that take nobody left out.</summary>
    public int TeamMask => Teams.Where(t => t.Joinable).Aggregate(0, (mask, t) => mask | Bit(t.Id));

    /// <summary>
    /// The teams with their players counted. <paramref name="active"/> lists the teams of the mode and their scores;
    /// a team that only the players name is added, and with neither, red and blue are assumed.
    /// </summary>
    /// <param name="joinable">The server's bitmask of teams that can be joined; 0 when it gave none.</param>
    public static IReadOnlyList<MatchTeam> CountTeams(IEnumerable<(int Team, int? Score)> active, IEnumerable<MatchPlayer> players, int joinable = 0)
    {
        var scores = new Dictionary<int, int?>();
        foreach ((int team, int? score) in active)
            if (Bit(team) != 0) scores[team] = score;
        List<MatchPlayer> playing = players.Where(p => !p.Spectator && Bit(p.Team) != 0).ToList();
        foreach (MatchPlayer p in playing) scores.TryAdd(p.Team, null);
        foreach (int team in Common.Gameplay.Teams.All)
            if ((joinable & Bit(team)) != 0) scores.TryAdd(team, null);
        if (scores.Count < 2)
        {
            scores.TryAdd(Common.Gameplay.Teams.Red, null);
            scores.TryAdd(Common.Gameplay.Teams.Blue, null);
        }

        var teams = new List<MatchTeam>();
        foreach (int team in scores.Keys.OrderBy(Bit))
        {
            List<MatchPlayer> own = playing.Where(p => p.Team == team).ToList();
            List<int> pings = own.Where(p => p.PingMs >= 0).Select(p => p.PingMs).ToList();
            teams.Add(new MatchTeam(team, own.Count, scores[team],
                pings.Count == 0 ? -1 : (int)System.Math.Round(pings.Average(), MidpointRounding.AwayFromZero),
                own.OrderByDescending(p => p.Score).Take(3).Select(p => p.Name).ToList(),
                joinable == 0 || (joinable & Bit(team)) != 0));
        }
        return teams;
    }

    /// <summary>"8:41"; with <paramref name="padded"/> "08:41". Empty for a match without a clock.</summary>
    public static string Clock(float seconds, bool padded = false)
    {
        if (!(seconds >= 0f) || seconds > 359999f) return "";
        int whole = (int)seconds;
        return $"{(whole / 60).ToString(padded ? "00" : "0")}:{whole % 60:00}";
    }
}
