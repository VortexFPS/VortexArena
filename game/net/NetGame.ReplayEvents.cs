using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Godot;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Services;
using VortexArena.Net;
using VortexArena.Net.Replay;

namespace VortexArena.Game.Net;

/// <summary>
/// [match events] The replay bar's event strip on the client (the 2026-12-21 round; docs/DEMOS.md "Match events"):
/// the filter shared by the strip, its filter list and <c>demo_events</c>, the two cvars, and the bar's inputs (who is
/// followed, the scoreboard's names and teams). The same for a local replay and a relay viewer: the bar's timeline is
/// the events' source either way (<see cref="IReplayMatchEvents"/>).
/// </summary>
public partial class NetGame
{
    private readonly ReplayEventFilter _replayEventFilter = new();
    private ScoreboardWire? _eventNamesFrom;
    private readonly Dictionary<int, (string Name, int Team)> _eventNames = new();
    private string? _eventHideText;
    private uint _eventKindMask = ReplayEventFilter.AllKinds;

    private const string EventsCvar = "cl_replay_events";
    private const string EventsHideCvar = "cl_replay_events_hide";
    private const string OthersCvar = "cl_replay_events_others";

    private bool ShowOthers() => CvarOr(ClientViewCvars, OthersCvar, 0f) != 0f;
    private const string GlobalCvar = "cl_replay_events_global";
    private bool ShowGlobal() => CvarOr(ClientViewCvars, GlobalCvar, 0f) != 0f;

    /// <summary>Hand a new replay bar its event-strip inputs (call before it enters the tree).</summary>
    private void ConfigureReplayEventStrip(VortexArena.Game.Hud.ReplayControlBar bar)
    {
        RegisterReplayEventCvarsAndCommands();
        bar.EventFilter = _replayEventFilter;
        bar.EventPerspective = EventPerspective;
        bar.EventKindMask = EventKindMask;
        bar.SetEventKindShown = SetEventKindShown;
        bar.ShowEvents = () => CvarOr(ClientViewCvars, EventsCvar, 1f) != 0f;
        bar.ShowOthers = ShowOthers;
        bar.SetShowOthers = on => ClientViewCvars.Set(OthersCvar, on ? "1" : "0");
        bar.ShowGlobal = ShowGlobal;
        bar.SetShowGlobal = on => ClientViewCvars.Set(GlobalCvar, on ? "1" : "0");
        bar.PlayerInfo = EventPlayerInfo;
        bar.EventPlayers = EventPlayers;
        bar.Pointing = () => ReplayPointing;
    }

    private (int Followed, int Team) EventPerspective()
    {
        int followed = ViewedPlayerId;
        int team = followed > 0 ? EventPlayerTeam(followed) : 0;
        // A single filtered player gives free flight a side too, so an enemy's mega still stands out.
        if (team == 0 && _replayEventFilter.TryGetOnlyPlayer(out int only))
            team = EventPlayerTeam(only);
        return (followed, team);
    }

    /// <summary>A player's team straight off the latest scoreboard. Per frame, so it allocates nothing: the names
    /// (<see cref="EventPlayerInfo"/>) are built only for hover text and the filter list, not on every new board.</summary>
    private int EventPlayerTeam(int id)
    {
        if (_client?.LatestScoreboard is not { } board)
            return 0;
        foreach (ScoreRowWire row in board.Rows)
            if (row.NetId == id)
                return row.Team;
        return 0;
    }

    /// <summary>Name and team for a replay id, from the latest scoreboard (rebuilt only when a new one arrives).</summary>
    private (string Name, int Team)? EventPlayerInfo(int id)
    {
        ScoreboardWire? board = _client?.LatestScoreboard;
        if (!ReferenceEquals(board, _eventNamesFrom))
        {
            _eventNamesFrom = board;
            // Kept, not cleared: a player who has left (or not yet joined, after a seek) keeps a name for hover text.
            if (board is not null)
                foreach (ScoreRowWire row in board.Rows)
                    _eventNames[row.NetId] = (StripColors(row.Name), row.Team);
        }
        if (_eventNames.TryGetValue(id, out var info))
            return info;
        // Not on any scoreboard seen yet (left before the playhead, or joins after it): the recording names every
        // joiner and leaver in its join / leave events, so ask those once per event list.
        if (_replayBar?.Timeline is IReplayMatchEvents source)
        {
            IReadOnlyList<ReplayMatchEvent> events = source.MatchEvents;
            for (int i = 0; i < events.Count; i++)
            {
                ReplayMatchEvent e = events[i];
                if (e.Actor != id || e.Kind is not (MatchEventKind.PlayerJoin or MatchEventKind.PlayerLeave))
                    continue;
                string name = e.Kind == MatchEventKind.PlayerJoin ? ReplayEventText.JoinName(e.Detail) : ReplayEventText.StripColorCodes(e.Detail);
                if (name.Length == 0)
                    continue;
                var found = (name, e.ObjectTeam != 0 ? e.ObjectTeam : e.ActorTeam);
                _eventNames[id] = found;
                return found;
            }
        }
        return null;
    }

    private IEnumerable<(int Id, string Name, int Team)> EventPlayers()
    {
        EventPlayerInfo(0); // refresh the cache
        var list = new List<(int, string, int)>();
        if (_client?.LatestScoreboard is { } board)
            foreach (ScoreRowWire row in board.Rows)
                if (!row.IsSpectator)
                    list.Add((row.NetId, StripColors(row.Name), row.Team));
        list.Sort(static (a, b) => a.Item3 != b.Item3 ? a.Item3.CompareTo(b.Item3) : string.Compare(a.Item2, b.Item2, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    private static string StripColors(string name) => VortexArena.Net.Demo.DemoMarkerClassifier.PlainLabel(name ?? "", 64);

    /// <summary>The kind mask from <c>cl_replay_events_hide</c> (parsed only when the text changes).</summary>
    private uint EventKindMask()
    {
        string text = ClientViewCvars.GetString(EventsHideCvar) ?? "";
        if (!string.Equals(text, _eventHideText, StringComparison.Ordinal))
        {
            _eventHideText = text;
            _eventKindMask = ParseHiddenKinds(text);
        }
        return _eventKindMask;
    }

    /// <summary>Every kind except those named (space or comma separated, case ignored; unknown names ignored).</summary>
    internal static uint ParseHiddenKinds(string text)
    {
        uint mask = ReplayEventFilter.AllKinds;
        foreach (string word in text.Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            if (Enum.TryParse(word, ignoreCase: true, out MatchEventKind k) && k != MatchEventKind.None)
                mask &= ~ReplayEventFilter.Bit(k);
        return mask;
    }

    internal static string HiddenKindsText(uint mask)
    {
        var sb = new StringBuilder();
        foreach (MatchEventKind k in Enum.GetValues<MatchEventKind>())
            if (k != MatchEventKind.None && (mask & ReplayEventFilter.Bit(k)) == 0)
                sb.Append(sb.Length > 0 ? " " : "").Append(k.ToString().ToLowerInvariant());
        return sb.ToString();
    }

    private void SetEventKindShown(MatchEventKind kind, bool shown)
    {
        uint mask = EventKindMask();
        mask = shown ? mask | ReplayEventFilter.Bit(kind) : mask & ~ReplayEventFilter.Bit(kind);
        ClientViewCvars.Set(EventsHideCvar, HiddenKindsText(mask));
    }

    private bool _replayEventCommandsRegistered;

    private void RegisterReplayEventCvarsAndCommands()
    {
        if (_replayEventCommandsRegistered)
            return;
        _replayEventCommandsRegistered = true;
        const string onHelp = "replay: show match events (frags, flag events, megas…) as icons above the seek bar (0 = a bare bar)";
        const string hideHelp = "replay: event kinds the seek bar leaves out, e.g. \"item death\" (the bar's filter list writes it; demo_events kinds lists them)";
        const string globalHelp = "replay: while following a player, also show flag / key / ball, point and round events they are not part of on the seek bar (1); default 0 = only their own (free flight shows everything)";
        const string enemyHelp = "replay: while following a player, also show other players' actions on the seek bar: opponents' pickups (megas, powerups, in orange) and anyone joining or leaving (1); default 0 = only the followed player's own events and the objective events";
        if (ClientViewCvars is VortexArena.Engine.Simulation.CvarService cs)
        {
            if (!cs.Has(EventsCvar)) cs.Register("cl_replay_events", "1", CvarFlags.Save, onHelp);
            if (!cs.Has(EventsHideCvar)) cs.Register("cl_replay_events_hide", "", CvarFlags.Save, hideHelp);
            if (!cs.Has(OthersCvar)) cs.Register("cl_replay_events_others", "0", CvarFlags.Save, enemyHelp);
            if (!cs.Has(GlobalCvar)) cs.Register("cl_replay_events_global", "0", CvarFlags.Save, globalHelp);
        }
        else
        {
            if (!ClientViewCvars.Has(EventsCvar)) ClientViewCvars.Register("cl_replay_events", "1", CvarFlags.Save);
            if (!ClientViewCvars.Has(EventsHideCvar)) ClientViewCvars.Register("cl_replay_events_hide", "", CvarFlags.Save);
            if (!ClientViewCvars.Has(OthersCvar)) ClientViewCvars.Register("cl_replay_events_others", "0", CvarFlags.Save);
            if (!ClientViewCvars.Has(GlobalCvar)) ClientViewCvars.Register("cl_replay_events_global", "0", CvarFlags.Save);
        }

        if (Menu.MenuState.Interp is not { } interp)
            return;
        interp.RegisterCommand("demo_events", args =>
        {
            if (!IsInstanceValid(this) || !IsInsideTree())
            {
                GD.Print("demo_events: no game session");
                return;
            }
            GD.Print(DemoEventsCommand(args));
        }, "demo_events [list [all]|kinds|player <id|name>|everyone|show <kind>|hide <kind>|others [on|off]|global [on|off]] — the replay bar's match events: list what the bar shows (all: every event), narrow it to players, or switch kinds");
    }

    /// <summary>The <c>demo_events</c> console command (its text is the answer).</summary>
    internal string DemoEventsCommand(IReadOnlyList<string> args)
    {
        if (_replayBar?.Timeline is not IReplayMatchEvents source)
            return "demo_events: not watching a replay";
        string sub = args.Count > 1 ? args[1].Trim().ToLowerInvariant() : "";
        string arg = args.Count > 2 ? string.Join(' ', args.Skip(2)).Trim() : "";
        switch (sub)
        {
            case "":
            case "list":
            {
                bool all = arg.Equals("all", StringComparison.OrdinalIgnoreCase);
                (int followed, int team) = EventPerspective();
                _replayEventFilter.SetPerspective(followed, team, EventKindMask(), ShowOthers(), ShowGlobal());
                var sb = new StringBuilder();
                int shown = 0;
                IReadOnlyList<ReplayMatchEvent> events = source.MatchEvents;
                for (int i = 0; i < events.Count; i++)
                {
                    ReplayMatchEvent e = events[i];
                    if (!all && (!_replayEventFilter.Judge(e).Visible || ReplayEventFilter.IsShadowedFrag(events, i)))
                        continue;
                    shown++;
                    sb.Append(ReplayEventText.HoverLine(e, id => EventPlayerInfo(id)?.Name ?? $"#{id}", WeaponDisplayName))
                      .Append('\n');
                }
                string who = _replayEventFilter.Players.Count > 0 ? $"{_replayEventFilter.Players.Count} filtered player(s)"
                    : followed > 0 ? $"following {EventPlayerInfo(followed)?.Name ?? $"#{followed}"}" : "free flight: everyone";
                return sb.Append($"{shown} of {source.MatchEvents.Count} events ({(all ? "all" : who)})").ToString();
            }
            case "kinds":
            {
                uint mask = EventKindMask();
                var sb = new StringBuilder();
                foreach (MatchEventKind k in Enum.GetValues<MatchEventKind>())
                    if (k != MatchEventKind.None)
                        sb.Append((mask & ReplayEventFilter.Bit(k)) != 0 ? "  [x] " : "  [ ] ")
                          .Append(k.ToString().ToLowerInvariant()).Append(" — ").Append(ReplayEventText.KindName(k)).Append('\n');
                return sb.Append($"(hidden kinds are saved in {EventsHideCvar})").ToString();
            }
            case "show":
            case "hide":
                if (!Enum.TryParse(arg, ignoreCase: true, out MatchEventKind kind) || kind == MatchEventKind.None)
                    return $"demo_events {sub}: unknown kind '{arg}' (demo_events kinds lists them)";
                SetEventKindShown(kind, sub == "show");
                return $"{kind.ToString().ToLowerInvariant()}: {(sub == "show" ? "shown" : "hidden")}";
            case "others":
            {
                bool on = arg.Length == 0 ? !ShowOthers() : arg is "1" or "on" or "yes";
                ClientViewCvars.Set(OthersCvar, on ? "1" : "0");
                return on ? "other players' pickups, joins and leaves: shown" : "other players' pickups, joins and leaves: hidden (only the followed player's)";
            }
            case "global":
            {
                bool on = arg.Length == 0 ? !ShowGlobal() : arg is "1" or "on" or "yes";
                ClientViewCvars.Set(GlobalCvar, on ? "1" : "0");
                return on ? "flag, objective and round events of others: shown" : "flag, objective and round events of others: hidden (only the followed player's)";
            }
            case "everyone":
                _replayEventFilter.ClearPlayers();
                return "events: the followed player's, or everyone's in free flight";
            case "player":
            {
                int id = ResolveEventPlayer(arg);
                if (id <= 0)
                    return $"demo_events player: no player '{arg}'";
                bool on = _replayEventFilter.TogglePlayer(id);
                return $"{EventPlayerInfo(id)?.Name ?? $"#{id}"}: {(on ? "added to" : "removed from")} the event filter";
            }
            default:
                return "usage: demo_events [list [all]|kinds|player <id|name>|everyone|show <kind>|hide <kind>|others [on|off]|global [on|off]]";
        }
    }

    private int ResolveEventPlayer(string arg)
    {
        if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            // Either the replay id the scoreboard uses, or the recorded one.
            if (EventPlayerInfo(id) is not null) return id;
            int replayId = ReplayMatchEvent.ReplayId(id);
            return EventPlayerInfo(replayId) is not null ? replayId : 0;
        }
        foreach ((int pid, string name, int _) in EventPlayers())
            if (name.Contains(arg, StringComparison.OrdinalIgnoreCase))
                return pid;
        return 0;
    }

    private static string WeaponDisplayName(string netName)
        => VortexArena.Common.Framework.Registry<Weapon>.ByName(netName) is { DisplayName.Length: > 0 } w ? w.DisplayName : netName;
}
