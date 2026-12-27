using System;
using System.Collections.Generic;

namespace VortexArena.Common.Gameplay;

/// <summary>Kind of match lead-change announcement emitted by <see cref="LeadTracker"/>.</summary>
public enum LeadEventKind
{
    FfaTaken,
    FfaLost,
    FfaTied,
    TeamTaken,
    TeamTied,
}

/// <summary>One lead-change announcement ready to dispatch to a player (FFA) or all clients (teamplay).</summary>
public readonly record struct LeadAnnouncement(
    LeadEventKind Kind,
    Player? TargetPlayer,
    int Team,
    string Text);

/// <summary>
/// Pure Godot-free match lead-change tracker (UW-0094, Xonotic FFA and teamplay lead announcements).
/// Tracks sole-leader and tied-leader transitions across active match play while suppressing warmup,
/// intermission, initial 0–0 ties, and rapid back-and-forth spam via a configurable cooldown.
/// </summary>
public sealed class LeadTracker
{
    public const float DefaultCooldownSeconds = 3.0f;

    /// <summary>Minimum seconds between lead announcements to the same player (FFA) or globally (teamplay).</summary>
    public float CooldownSeconds { get; set; } = DefaultCooldownSeconds;

    // FFA state
    private bool _ffaInitialized;
    private bool _ffaWasTied;
    private readonly HashSet<Player> _prevFfaLeaders = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Player, float> _ffaLastAnnouncedAt = new(ReferenceEqualityComparer.Instance);
    private readonly List<Player> _curFfaLeaders = new();

    // Teamplay state
    private bool _teamInitialized;
    private int _prevLeadingTeam;
    private bool _prevTeamTied;
    private float _lastTeamAnnounceAt = float.NegativeInfinity;
    private readonly List<int> _curTeamLeaders = new(4);

    /// <summary>Clear tracked leader history and cooldowns (called on map reset and warmup end).</summary>
    public void Reset()
    {
        _ffaInitialized = false;
        _ffaWasTied = false;
        _prevFfaLeaders.Clear();
        _ffaLastAnnouncedAt.Clear();
        _curFfaLeaders.Clear();

        _teamInitialized = false;
        _prevLeadingTeam = 0;
        _prevTeamTied = false;
        _lastTeamAnnounceAt = float.NegativeInfinity;
        _curTeamLeaders.Clear();
    }

    /// <summary>
    /// Evaluate current FFA standings and append any lead-change announcements to <paramref name="output"/>.
    /// Does nothing while <paramref name="isMatchActive"/> is false (warmup / pre-match / intermission)
    /// or when fewer than 2 players are competing.
    /// </summary>
    public void EvaluateFfa(
        IReadOnlyList<(Player Player, int Score)> standings,
        float now,
        bool isMatchActive,
        List<LeadAnnouncement> output)
    {
        output.Clear();
        if (!isMatchActive || standings is null || standings.Count < 2)
            return;

        int maxScore = int.MinValue;
        for (int i = 0; i < standings.Count; i++)
        {
            if (standings[i].Score > maxScore)
                maxScore = standings[i].Score;
        }

        _curFfaLeaders.Clear();
        for (int i = 0; i < standings.Count; i++)
        {
            if (standings[i].Score == maxScore)
                _curFfaLeaders.Add(standings[i].Player);
        }

        bool nowTied = _curFfaLeaders.Count > 1;

        if (!_ffaInitialized)
        {
            _ffaInitialized = true;
            // Suppress initial all-zero / all-equal tie at match start.
            if (nowTied && maxScore <= 0)
            {
                _prevFfaLeaders.Clear();
                _ffaWasTied = true;
                return;
            }
        }

        if (!nowTied)
        {
            Player soleLeader = _curFfaLeaders[0];
            bool wasAlreadySoleLeader = !_ffaWasTied && _prevFfaLeaders.Count == 1 && _prevFfaLeaders.Contains(soleLeader);
            if (!wasAlreadySoleLeader)
            {
                if (CanAnnounceFfa(soleLeader, now))
                {
                    _ffaLastAnnouncedAt[soleLeader] = now;
                    output.Add(new LeadAnnouncement(LeadEventKind.FfaTaken, soleLeader, Teams.None, "^2You have taken the lead!"));
                }

                foreach (Player prev in _prevFfaLeaders)
                {
                    if (ReferenceEquals(prev, soleLeader))
                        continue;
                    if (CanAnnounceFfa(prev, now))
                    {
                        _ffaLastAnnouncedAt[prev] = now;
                        output.Add(new LeadAnnouncement(LeadEventKind.FfaLost, prev, Teams.None, "^1You have lost the lead!"));
                    }
                }
            }
        }
        else
        {
            // Multiple players share the top score. Avoid announcing a tie if nobody has scored yet and nobody held lead.
            bool meaningfulTie = _prevFfaLeaders.Count > 0 || maxScore > 0;
            bool sameSet = _ffaWasTied && _prevFfaLeaders.Count == _curFfaLeaders.Count;
            if (sameSet)
            {
                for (int i = 0; i < _curFfaLeaders.Count; i++)
                {
                    if (!_prevFfaLeaders.Contains(_curFfaLeaders[i]))
                    {
                        sameSet = false;
                        break;
                    }
                }
            }

            if (meaningfulTie && !sameSet)
            {
                for (int i = 0; i < _curFfaLeaders.Count; i++)
                {
                    Player p = _curFfaLeaders[i];
                    if (CanAnnounceFfa(p, now))
                    {
                        _ffaLastAnnouncedAt[p] = now;
                        output.Add(new LeadAnnouncement(LeadEventKind.FfaTied, p, Teams.None, "^3You are tied for the lead!"));
                    }
                }

                foreach (Player prev in _prevFfaLeaders)
                {
                    if (_curFfaLeaders.Contains(prev))
                        continue;
                    if (CanAnnounceFfa(prev, now))
                    {
                        _ffaLastAnnouncedAt[prev] = now;
                        output.Add(new LeadAnnouncement(LeadEventKind.FfaLost, prev, Teams.None, "^1You have lost the lead!"));
                    }
                }
            }
        }

        _prevFfaLeaders.Clear();
        if (!nowTied || maxScore > 0)
        {
            for (int i = 0; i < _curFfaLeaders.Count; i++)
                _prevFfaLeaders.Add(_curFfaLeaders[i]);
        }
        _ffaWasTied = nowTied;
    }

    /// <summary>
    /// Evaluate current teamplay standings and append any global lead-change announcement to
    /// <paramref name="output"/>. Does nothing while <paramref name="isMatchActive"/> is false or with
    /// fewer than 2 teams.
    /// </summary>
    public void EvaluateTeamplay(
        IReadOnlyList<(int Team, int Score)> teamScores,
        float now,
        bool isMatchActive,
        List<LeadAnnouncement> output)
    {
        output.Clear();
        if (!isMatchActive || teamScores is null || teamScores.Count < 2)
            return;

        int maxScore = int.MinValue;
        for (int i = 0; i < teamScores.Count; i++)
        {
            if (teamScores[i].Score > maxScore)
                maxScore = teamScores[i].Score;
        }

        _curTeamLeaders.Clear();
        for (int i = 0; i < teamScores.Count; i++)
        {
            if (teamScores[i].Score == maxScore)
                _curTeamLeaders.Add(teamScores[i].Team);
        }

        bool nowTied = _curTeamLeaders.Count > 1;

        if (!_teamInitialized)
        {
            _teamInitialized = true;
            if (nowTied && maxScore <= 0)
            {
                _prevLeadingTeam = 0;
                _prevTeamTied = true;
                return;
            }
        }

        if (!nowTied)
        {
            int leader = _curTeamLeaders[0];
            if (leader != _prevLeadingTeam || _prevTeamTied)
            {
                _prevLeadingTeam = leader;
                _prevTeamTied = false;
                if (now - _lastTeamAnnounceAt >= CooldownSeconds)
                {
                    _lastTeamAnnounceAt = now;
                    output.Add(new LeadAnnouncement(LeadEventKind.TeamTaken, null, leader, TeamTakesLeadMessage(leader)));
                }
            }
        }
        else
        {
            if (!_prevTeamTied && _prevLeadingTeam != 0)
            {
                _prevLeadingTeam = 0;
                _prevTeamTied = true;
                if (now - _lastTeamAnnounceAt >= CooldownSeconds)
                {
                    _lastTeamAnnounceAt = now;
                    output.Add(new LeadAnnouncement(LeadEventKind.TeamTied, null, Teams.None, "^3Teams are tied!"));
                }
            }
            else
            {
                _prevLeadingTeam = 0;
                _prevTeamTied = true;
            }
        }
    }

    /// <summary>Format the classic Xonotic team lead-taken centerprint message for a team color code.</summary>
    public static string TeamTakesLeadMessage(int team) => team switch
    {
        Teams.Red    => "^1Red team takes the lead!",
        Teams.Blue   => "^4Blue team takes the lead!",
        Teams.Yellow => "^3Yellow team takes the lead!",
        Teams.Pink   => "^6Pink team takes the lead!",
        _            => $"^2{Teams.Name(team)} team takes the lead!",
    };

    private bool CanAnnounceFfa(Player player, float now)
    {
        if (!_ffaLastAnnouncedAt.TryGetValue(player, out float last))
            return true;
        return now - last >= CooldownSeconds;
    }
}
