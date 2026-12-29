using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using BitWriter = VortexArena.Net.BitWriter;
using VortexArena.Net.Demo;
using NVec3 = System.Numerics.Vector3;

namespace VortexArena.Game.Net;

/// <summary>
/// [T78] Demo format v3 on the server (planning/specs/demo-replay-and-spectator.md §4, §15): the recording taps the
/// v2 sink did not have — score blocks, the match clock, the Onslaught radar graph, per-player view angles, chat,
/// Fireball blasts and timeline markers — and the replay half that sends the RECORDED state in place of the inert
/// replay world's own. Kept in its own partial so ServerNet.cs only carries one-line call sites.
///
/// Per message, what is recorded and what is deliberately not:
/// <list type="bullet">
///   <item>Scoreboard + score layout (snapshot blocks), MatchState, RadarLinks: sticky state blocks
///   (<see cref="DemoStateChannel"/>) — the replay HUD's scoreboard, timer and ONS radar.</item>
///   <item>Public chat always; team and spectator chat only into an omniscient server recording; private
///   <c>tell</c> never (<see cref="DemoChatPolicy"/>).</item>
///   <item>FireballBlast: an event, like the effects it sits beside.</item>
///   <item>NOT recorded: <c>OnslaughtRadar</c> (one player's "open the spawn picker" prompt — UI for that player, not
///   match content); <c>ModFrame</c> (a per-connection mod-offer negotiation; a demo carrying mod offers would make
///   playback fetch and run code, which belongs to the §16 embedded-module bump with its hash pinning, not here);
///   minigames (not part of the match picture). [T78 recorder gaps, 2026-12-17] The waypoint sprites, items-time
///   table, gametype status block, map vote, attached damage and each player's HUD are now recorded with the
///   spectator's view: ServerNet.DemoLive.cs.</item>
/// </list>
/// </summary>
public sealed partial class ServerNet
{
    // Recording gates: what was last handed to the current sink (reset when a different sink is attached, so a new
    // recording starts with every block).
    private IDemoSink? _demoTapSink;
    private int _demoScoreVersion;
    private uint _demoScoreInfoHash;
    private bool _demoRoundStarted;
    private bool _demoWarmup;
    private readonly BitWriter _demoBlockWriter = new(1024);
    private readonly List<DemoViewAngle> _demoAngles = new();

    // Replay: the recorded score blocks this snapshot sends (null = no recorded state, the live world's is used).
    private byte[]? _replayScoreInfo;
    private byte[]? _replayScoreboard;
    private readonly ReplayMatchClockGate _replayMatchClock = new();
    private int _lastReplayRadarVersion = -1;

    /// <summary>Distinct gate values for recorded blocks, so a peer's "last sent" from the live world can never equal
    /// a recorded version by accident (both start small).</summary>
    private static int ReplayScoreGate(int version) => 0x40000000 | version;
    private static uint ReplayScoreInfoGate(int version) => 0xA5000000u ^ (uint)version;

    /// <summary>
    /// Once per broadcast, after <c>BuildScoreboard</c>: in a replay swap in the recorded score blocks; when recording,
    /// hand the sink this tick's view angles, changed score blocks and round/match edges. Called right after the
    /// entity set was recorded, which keeps the per-tick frame order of spec §5 (entities, angles, state, events).
    /// </summary>
    private void DemoTapAfterScoreboard()
    {
        ApplyReplayScores();
        RelayCaptureSharedScores(); // [T80] the relay's per-viewer snapshots swap these and put them back
        if (DemoSink is not { } sink)
        {
            _demoTapSink = null;
            ListenForMatchEvents(false);
            return;
        }
        ListenForMatchEvents(ReplaySource is null); // a replay's inert world raises none; a recording of one adds none
        // Nested under net.send (not a node-level system, so no TopLevelNodeScopes entry): the recording's share of
        // the broadcast — view angles, score-block encodes, edge checks — visible on its own in a capture.
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("net.demo");
        bool newSink = !ReferenceEquals(sink, _demoTapSink);
        if (newSink)
        {
            _demoTapSink = sink;
            _demoScoreVersion = int.MinValue;
            _demoScoreInfoHash = 0;
            _demoRoundStarted = _world.Rounds is { IsRoundStarted: true };
            _demoWarmup = _world.Warmup.WarmupStage;
            _lastMatchStateKey = default; // send (and so record) the match clock this tick, not at the next heartbeat
        }

        // View angles (QC v_angle): where every in-game player LOOKS — the body's networked angles carry no pitch.
        _demoAngles.Clear();
        foreach (Player p in _world.Clients.Players)
        {
            if (p.IsObserver)
                continue;
            NVec3 view = p.ViewAngles != NVec3.Zero ? p.ViewAngles : p.Angles;
            _demoAngles.Add(new DemoViewAngle(NetIdFor(p), view));
        }
        sink.RecordViewAngles(_demoAngles);

        // Score blocks, only when the layout or a value changed (ping/loss drift does not bump the version and is
        // not worth a block per tick in a replay). No per-viewer item tally: a replay viewer is nobody's inventory.
        if (_scoreInfoHash != _demoScoreInfoHash)
        {
            _demoScoreInfoHash = _scoreInfoHash;
            _demoBlockWriter.Reset();
            ScoreInfoBlock.Serialize(_demoBlockWriter);
            sink.RecordState(DemoStateChannel.ScoreInfo, _demoBlockWriter.WrittenSpan);
        }
        if (_scoreVersion != _demoScoreVersion)
        {
            _demoScoreVersion = _scoreVersion;
            _demoBlockWriter.Reset();
            ScoreboardBlock.Serialize(_demoBlockWriter, _scoreRows, _scoreTeams, _scoreRankings, _scoreSpeedAward);
            sink.RecordState(DemoStateChannel.Scoreboard, _demoBlockWriter.WrittenSpan);
        }

        RecordDemoLiveState(sink, newSink); // [T78 recorder gaps] mode status + per-player HUDs (ServerNet.DemoLive.cs)

        // Round and match edges: they have no broadcast notification of their own to classify.
        bool roundStarted = _world.Rounds is { IsRoundStarted: true };
        if (roundStarted && !_demoRoundStarted)
            sink.AddMarker(DemoMarkerKind.RoundStart, "Round start", -1);
        _demoRoundStarted = roundStarted;
        bool warmup = _world.Warmup.WarmupStage;
        if (_demoWarmup && !warmup)
        {
            sink.AddMarker(DemoMarkerKind.MatchStart, "Match start", -1);
            if (ReplaySource is null)
                sink.RecordMatchEvent(new DemoMatchEvent(0, MatchEventKind.MatchStart, 0, 0, 0, 0, ObjectiveType.None, 0, ""));
        }
        _demoWarmup = warmup;
    }

    /// <summary>An automatic marker for a broadcast notification that is a highlight (a frag, a flag event, a round
    /// end — <see cref="DemoMarkerClassifier"/>). Called from the notification demo tap, before encoding.</summary>
    private void RecordDemoMarker(in NotificationDispatch d)
    {
        if (DemoSink is not { } sink)
            return;
        if (DemoMarkerClassifier.Classify(d.Notification.RegistryName) is { } kind)
            sink.AddMarker(kind, DemoMarkerClassifier.PlainLabel(d.Text), -1);
        // [match events] Every mode announces a round's end with the same INFO notifications; that is the one place
        // all of them meet, so the round-end event is taken from there rather than from each mode's round code.
        if (ReplaySource is null
            && DemoRoundEndEvent.Classify(d.Notification.RegistryName, d.StringArgs is { Length: > 0 } a ? a[0] : null)
                is { } end)
            sink.RecordMatchEvent(new DemoMatchEvent(0, MatchEventKind.RoundEnd, 0, 0, 0, 0, ObjectiveType.None,
                DemoMatchEvent.TeamByte(end.Team), end.Detail));
    }

    // =====================================================================================
    //  [match events] Gameplay's match moments into the recording
    // =====================================================================================

    private bool _matchEventsHooked;
    private Action<MatchEvent>? _onMatchEvent;

    /// <summary>Subscribe to <see cref="MatchEvents.Raised"/> only while something records, so a match with no
    /// recording pays nothing (a raise with no listener is one null check). Idempotent.</summary>
    private void ListenForMatchEvents(bool on)
    {
        if (on == _matchEventsHooked)
            return;
        _onMatchEvent ??= RecordMatchEvent;
        if (on)
            MatchEvents.Raised += _onMatchEvent;
        else
            MatchEvents.Raised -= _onMatchEvent;
        _matchEventsHooked = on;
    }

    /// <summary>One gameplay match moment into the recording, players as their net ids (the ids the recorded entities
    /// carry), at the last recorded tick. A player this server has no id for (another world's entity, in a process that
    /// hosts two) is recorded as nobody rather than given a new id.</summary>
    private void RecordMatchEvent(MatchEvent e)
    {
        if (DemoSink is not { } sink || ReplaySource is not null)
            return;
        sink.RecordMatchEvent(new DemoMatchEvent(0, e.Kind, DemoEventId(e.Actor), DemoEventId(e.Other),
            DemoMatchEvent.TeamByte(e.Actor?.Team ?? 0f), DemoMatchEvent.TeamByte(e.Other?.Team ?? 0f), e.Object,
            DemoMatchEvent.TeamByte(e.ObjectTeam), e.Detail));
    }

    private ushort DemoEventId(VortexArena.Common.Framework.Entity? entity)
        => entity is Player p && _playerNetIds.TryGetValue(p, out int id) ? DemoMatchEvent.IdUShort(id) : (ushort)0;

    /// <summary>The current recording's match-clock block (called where SendMatchState builds its packet).</summary>
    private void RecordDemoMatchState(ReadOnlySpan<byte> packet) => DemoSink?.RecordState(DemoStateChannel.MatchState, packet);

    /// <summary>The current recording's radar graph (the RadarLinks packet without its control byte and sequence).</summary>
    private void RecordDemoRadarLinks(ReadOnlySpan<byte> packet)
    {
        if (DemoSink is { } sink && packet.Length > DemoStateIndex.RadarLinksHeaderBytes)
            sink.RecordState(DemoStateChannel.RadarLinks, DemoStateIndex.RadarLinksBody(packet));
    }

    /// <summary>
    /// [T78] Record one delivered chat line. The host calls it once per message (not per recipient), from
    /// <c>Commands.ChatRecorded</c>; <see cref="DemoChatPolicy"/> decides whether this recording may keep it. It goes
    /// in as the ServerPrint packet a client received, so forward playback shows it exactly as it was printed.
    /// </summary>
    public void RecordDemoChat(DemoChatScope scope, string line)
    {
        if (string.IsNullOrEmpty(line) || DemoSink is not { } sink)
            return;
        // [T80] Through IDemoSink.RecordChat, so a fan-out (a recording + the relay uplink) applies each sink's own
        // policy: team chat may go into the server's file, never up to the relay.
        sink.RecordChat(scope, DemoEventIndex.EncodeChat(line));
    }

    /// <summary>
    /// [T78] Drop a user bookmark into the current recording at the last recorded tick (spec §17.1). Returns null when
    /// nothing is recording or the press is inside <paramref name="minIntervalSeconds"/> of the author's last one.
    /// </summary>
    public DemoMarker? AddDemoBookmark(Player? author, string label, double minIntervalSeconds)
        => DemoSink?.AddMarker(DemoMarkerKind.UserBookmark, label, author is null ? -1 : NetIdFor(author),
            minIntervalSeconds);

    // =====================================================================================
    //  Replay: send the recorded state instead of the inert replay world's
    // =====================================================================================

    private void ApplyReplayScores()
    {
        _replayScoreInfo = null;
        _replayScoreboard = null;
        if (ReplaySource is not IReplayStateSource rs)
            return;
        if (rs.TryGetState(DemoStateChannel.ScoreInfo, out byte[] info, out int infoVersion))
        {
            _replayScoreInfo = info;
            _scoreInfoHash = ReplayScoreInfoGate(infoVersion);
        }
        if (rs.TryGetState(DemoStateChannel.Scoreboard, out byte[] board, out int boardVersion))
        {
            _replayScoreboard = board;
            _scoreVersion = ReplayScoreGate(boardVersion);
        }
    }

    /// <summary>The score layout block for this snapshot: the recorded one in a v3 replay, else the live one.</summary>
    private void WriteScoreInfoBlock(BitWriter w)
    {
        if (_replayScoreInfo is { } recorded)
            w.WriteBytes(recorded);
        else
            ScoreInfoBlock.Serialize(w);
    }

    /// <summary>The scoreboard block for this snapshot: the recorded one in a v3 replay, else the live one.</summary>
    private void WriteScoreboardBlock(BitWriter w)
    {
        if (_replayScoreboard is { } recorded)
            w.WriteBytes(recorded);
        else
            ScoreboardBlock.Serialize(w, _scoreRows, _scoreTeams, _scoreRankings, _scoreSpeedAward, _itemStatsScratch);
    }

    /// <summary>
    /// In a v3 replay, send the recorded match clock (rebased onto this world's clock) instead of the replay world's.
    /// Returns false when there is none (not a replay, or a v2 demo), and the live path runs. When it goes out, and
    /// with which game start while paused, is <see cref="ReplayMatchClockGate"/>'s call: about 2.5 resends a second
    /// while paused (not one every few ticks as the offset slides), changes at once, a 1 s heartbeat otherwise.
    /// </summary>
    private bool TrySendReplayMatchState()
    {
        if (TrySendRoutedMatchState()) // [T80] a relay: each DVR viewer's own clock
            return true;
        if (ReplaySource is not IReplayStateSource rs || rs.RebasedMatchState() is not { } rebased)
            return false;
        // Movie frames can span many server ticks, or share a stamp. The in-process
        // capture needs the sampled clock every frame, not a network drift estimate.
        byte[]? packet = VideoCaptureHook.Active ? rebased : _replayMatchClock.Next(rebased, _world.Time, rs.MatchClockFrozen);
        if (packet is null)
            return true;
        foreach (PeerState st in _peers.Values)
            if (st.Accepted && st.Player is not null)
                SendPacket(st.PeerId, packet, reliable: true);
        return true;
    }

    /// <summary>
    /// In a v3 replay of an Onslaught match, send the recorded radar graph under this host's own sequence. Mirrors
    /// the live cadence: every broadcast while the graph is non-empty (best effort), and the empty graph once,
    /// reliably. Returns false when nothing was recorded (the live path runs).
    /// </summary>
    private bool TrySendReplayRadarLinks()
    {
        if (TrySendRoutedRadarLinks(out bool handled)) // [T80] a relay: each viewer's graph from their own instant
            return handled;
        if (ReplaySource is not IReplayStateSource rs || !rs.TryGetState(DemoStateChannel.RadarLinks, out byte[] body, out int version))
            return false;
        bool empty = DemoStateIndex.RadarLinksEmpty(body);
        if (empty && version == _lastReplayRadarVersion)
            return true;
        _lastReplayRadarVersion = version;
        byte[] packet = DemoStateIndex.EncodeRadarLinks(body, ++_radarLinkSequence);
        foreach (PeerState st in _peers.Values)
            if (st.Accepted && st.Player is not null)
                SendPacket(st.PeerId, packet, reliable: empty);
        return true;
    }
}
