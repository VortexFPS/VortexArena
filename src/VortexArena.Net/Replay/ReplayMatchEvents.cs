using System.Collections.Generic;
using VortexArena.Common.Gameplay;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Replay;

/// <summary>
/// One match moment on a replay's timeline (a <see cref="DemoMatchEvent"/> as the viewer sees it): when, in timeline
/// seconds, and who, as the player ids the replay shows (the recorded id plus <see cref="DemoFormat.ReplayPlayerIdOffset"/>,
/// the ids the scoreboard and the follow camera use). 0 = nobody.
/// </summary>
public readonly record struct ReplayMatchEvent(
    double Seconds,
    MatchEventKind Kind,
    int Actor,
    int Other,
    int ActorTeam,
    int OtherTeam,
    ObjectiveType Object,
    int ObjectTeam,
    string Detail)
{
    /// <summary>A recorded event at <paramref name="seconds"/>, its ids moved into the replay's id space.</summary>
    public static ReplayMatchEvent FromDemo(in DemoMatchEvent e, double seconds)
        => new(seconds, e.Kind, ReplayId(e.Actor), ReplayId(e.Other), e.ActorTeam, e.OtherTeam, e.Object, e.ObjectTeam,
            e.Detail ?? "");

    /// <summary>The id a replay shows for recorded player id <paramref name="recorded"/> (0 stays 0).</summary>
    public static int ReplayId(int recorded)
        => recorded <= 0 ? 0 : recorded < DemoFormat.LiveEntityIdBase ? recorded + DemoFormat.ReplayPlayerIdOffset : recorded;
}

/// <summary>
/// A replay timeline that can list its match events (frags, flag events, megas…) for the control bar's event strip,
/// oldest first, in timeline seconds. <see cref="MatchEventsVersion"/> changes whenever the list does, so a drawer
/// lays out again only then. A file replay lists the whole recording; a relay viewer the events its window holds.
/// </summary>
public interface IReplayMatchEvents
{
    IReadOnlyList<ReplayMatchEvent> MatchEvents { get; }

    int MatchEventsVersion { get; }
}
