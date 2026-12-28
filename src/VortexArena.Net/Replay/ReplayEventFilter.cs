using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;

namespace VortexArena.Net.Replay;

/// <summary>How the event strip draws one event, after the filter.</summary>
public enum ReplayEventLook : byte
{
    Hidden = 0,
    /// <summary>The watched player's own moment (their frag, their pickup), or anyone's in free flight.</summary>
    Normal,
    /// <summary>The watched player died (killed, or by themself).</summary>
    Death,
    /// <summary>Drawn in a team's colour (<see cref="ReplayEventVerdict.Team"/>): objective and round events, which are
    /// global and are told apart by whose flag, key, point or round it was.</summary>
    Team,
    /// <summary>An enemy of the watched player picked up an item that matters: shown, in its own colour, only when
    /// <see cref="ReplayEventFilter.ShowOthers"/> is on (owner decision 2026-12-21: off by default; mostly for duels).</summary>
    EnemyItem,
}

/// <summary>The filter's answer for one event.</summary>
public readonly record struct ReplayEventVerdict(ReplayEventLook Look, int Team)
{
    public bool Visible => Look != ReplayEventLook.Hidden;
}

/// <summary>
/// Which match events the replay bar's strip shows, and how (planning/demo-features: the 2026-12-21 match-events round).
/// The rules the owner set:
/// <list type="bullet">
///   <item>Per-player events (frags, deaths, carrier kills, item pickups, revives, eliminations, race times) are the
///   watched player's: their own, and the frags in which they died. In free flight, everyone's.</item>
///   <item>A player filter (one or more players) replaces "the watched player", in free flight too.</item>
///   <item>Global events (flag/key/ball pickups, drops, returns and scores; points captured or destroyed; Nexball fouls;
///   rounds; the match start), in the colour of the team they concern: everyone's in free flight; while watching a
///   player, only theirs unless <see cref="ShowGlobal"/> (owner, 2026-12-21: off by default).</item>
///   <item>Other players' actions — an enemy's item pickup (in its own colour; an enemy is anyone not watched and not on
///   the perspective team, so it works in a duel too) and anyone's join or leave — show only with
///   <see cref="ShowOthers"/> (owner, 2026-12-21: off by default). In free flight with no filter, everyone's show.</item>
///   <item>A kind switched off in the kind mask never shows.</item>
/// </list>
/// Pure and allocation-free per event, so the strip runs it over every event when the perspective changes.
/// </summary>
public sealed class ReplayEventFilter
{
    private readonly HashSet<int> _players = new();

    /// <summary>Bit <c>1 &lt;&lt; (int)kind</c> set = that kind shows. Default: every kind.</summary>
    public uint KindMask { get; set; } = AllKinds;

    /// <summary>Every kind's bit.</summary>
    public const uint AllKinds = 0xFFFFFFFEu;

    /// <summary>The player the camera follows (replay id), or 0 in free flight.</summary>
    public int Followed { get; set; }

    /// <summary>The team the strip is seen from: the followed player's (or the single filtered player's) team, 0 when
    /// there is none (free flight, a team-less mode). Decides what counts as an enemy.</summary>
    public int PerspectiveTeam { get; set; }

    /// <summary>The player filter (replay ids). Empty = the default (the followed player, or everyone in free flight).</summary>
    public IReadOnlyCollection<int> Players => _players;

    /// <summary>The filtered player when exactly one is chosen (no enumerator box: asked every frame).</summary>
    public bool TryGetOnlyPlayer(out int id)
    {
        id = 0;
        if (_players.Count != 1)
            return false;
        foreach (int p in _players) // HashSet's struct enumerator
            id = p;
        return true;
    }

    /// <summary>Bumped on every change, so the strip knows to run the filter again.</summary>
    public int Version { get; private set; }

    public void SetPlayers(IEnumerable<int> ids)
    {
        _players.Clear();
        foreach (int id in ids)
            if (id > 0)
                _players.Add(id);
        Version++;
    }

    public bool TogglePlayer(int id)
    {
        bool on = id > 0 && (_players.Remove(id) ? false : _players.Add(id));
        Version++;
        return on;
    }

    public void ClearPlayers()
    {
        if (_players.Count == 0)
            return;
        _players.Clear();
        Version++;
    }

    /// <summary>Show other players' actions (enemies' pickups, anyone's join or leave) beside the watched player's own
    /// events. Off by default.</summary>
    public bool ShowOthers { get; private set; }

    /// <summary>Show global events (objectives, points, rounds, the match start) that the watched player is not part
    /// of. Off by default (owner, 2026-12-21); their own objective events always show.</summary>
    public bool ShowGlobal { get; private set; }

    /// <summary>Set the perspective; bumps <see cref="Version"/> only when something changed.</summary>
    public void SetPerspective(int followed, int team, uint kindMask, bool showOthers = false, bool showGlobal = false)
    {
        if (followed == Followed && team == PerspectiveTeam && kindMask == KindMask && showOthers == ShowOthers
            && showGlobal == ShowGlobal)
            return;
        Followed = followed;
        PerspectiveTeam = team;
        KindMask = kindMask;
        ShowOthers = showOthers;
        ShowGlobal = showGlobal;
        Version++;
    }

    /// <summary>True for kinds that belong to a player (filtered by perspective); false for global ones.</summary>
    public static bool IsPerPlayer(MatchEventKind kind) => kind switch
    {
        MatchEventKind.Frag or MatchEventKind.Death or MatchEventKind.CarrierKill or MatchEventKind.Item
            or MatchEventKind.Revive or MatchEventKind.Eliminated or MatchEventKind.RaceFinish
            or MatchEventKind.RaceRecord or MatchEventKind.PlayerJoin or MatchEventKind.PlayerLeave => true,
        _ => false,
    };

    public static uint Bit(MatchEventKind kind) => (uint)kind is > 0 and < 32 ? 1u << (int)kind : 0u;

    public ReplayEventVerdict Judge(in ReplayMatchEvent e)
    {
        if ((KindMask & Bit(e.Kind)) == 0)
            return default;
        bool everyone = _players.Count == 0 && Followed <= 0;
        if (!IsPerPlayer(e.Kind))
            return everyone || ShowGlobal || Watched(e.Actor) || Watched(e.Other)
                ? new ReplayEventVerdict(ReplayEventLook.Team, GlobalTeam(e))
                : default;

        if (everyone)
            return e.Kind is MatchEventKind.PlayerJoin or MatchEventKind.PlayerLeave
                ? new ReplayEventVerdict(ReplayEventLook.Team, GlobalTeam(e))
                : new ReplayEventVerdict(e.Kind == MatchEventKind.Death ? ReplayEventLook.Death : ReplayEventLook.Normal,
                    e.ActorTeam);

        bool actor = Watched(e.Actor), other = Watched(e.Other);
        switch (e.Kind)
        {
            case MatchEventKind.Death:
            case MatchEventKind.Eliminated:
                if (actor)
                    return new ReplayEventVerdict(ReplayEventLook.Death, e.ActorTeam);
                break;
            case MatchEventKind.Frag:
            case MatchEventKind.CarrierKill:
                if (actor)
                    return new ReplayEventVerdict(ReplayEventLook.Normal, e.ActorTeam);
                if (other)
                    return new ReplayEventVerdict(ReplayEventLook.Death, e.OtherTeam);
                break;
            case MatchEventKind.Revive:
                // Revived, or the one who revived.
                if (actor || other)
                    return new ReplayEventVerdict(ReplayEventLook.Normal, e.ActorTeam);
                break;
            case MatchEventKind.Item:
                if (actor)
                    return new ReplayEventVerdict(ReplayEventLook.Normal, e.ActorTeam);
                if (ShowOthers && e.Actor > 0 && (PerspectiveTeam == 0 || e.ActorTeam != PerspectiveTeam))
                    return new ReplayEventVerdict(ReplayEventLook.EnemyItem, e.ActorTeam);
                break;
            case MatchEventKind.PlayerJoin:
            case MatchEventKind.PlayerLeave:
                // In the team's colour either way: their own, or (with ShowOthers) anyone's.
                if (actor || ShowOthers)
                    return new ReplayEventVerdict(ReplayEventLook.Team, GlobalTeam(e));
                break;
            default:
                if (actor)
                    return new ReplayEventVerdict(ReplayEventLook.Normal, e.ActorTeam);
                break;
        }
        return default;
    }

    /// <summary>
    /// A frag that a carrier kill right beside it already tells (the recorder raises both for one kill: the frag from
    /// the damage code, then the carrier kill from the mode). The strip shows the carrier kill alone, one icon per
    /// kill. Looks at the neighbours only: events of one instant are recorded together.
    /// </summary>
    public static bool IsShadowedFrag(IReadOnlyList<ReplayMatchEvent> events, int index)
    {
        ReplayMatchEvent e = events[index];
        if (e.Kind != MatchEventKind.Frag)
            return false;
        for (int j = index + 1; j < events.Count && j <= index + 3; j++)
        {
            ReplayMatchEvent n = events[j];
            if (n.Seconds - e.Seconds > 0.05)
                break;
            if (n.Kind == MatchEventKind.CarrierKill && n.Actor == e.Actor && n.Other == e.Other)
                return true;
        }
        return false;
    }

    private bool Watched(int id)
        => id > 0 && (_players.Count > 0 ? _players.Contains(id) : id == Followed);

    /// <summary>The team a global event is about: the flag, key or point's team; a ball's carrier's; a round's winner.</summary>
    private static int GlobalTeam(in ReplayMatchEvent e)
        => e.ObjectTeam != 0 ? e.ObjectTeam : e.ActorTeam;
}
