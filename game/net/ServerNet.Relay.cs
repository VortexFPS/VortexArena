using System;
using System.Collections.Generic;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using BitWriter = VortexArena.Net.BitWriter;

namespace VortexArena.Game.Net;

/// <summary>
/// [T80 F2] The relay host's per-viewer routing (planning/specs/demo-replay-and-spectator.md §18.5) and the relay
/// fields of the handshake and server info. Kept in its own partial so ServerNet.cs carries only one-line call sites.
///
/// <para>A relay host is a replay host whose <see cref="ServerNet.ReplaySource"/> is the shared, delayed live playback.
/// <see cref="ReplayRouter"/> adds the per-viewer half: a viewer who paused or rewound has a private source, and THAT
/// viewer's snapshot entities, score blocks, match clock and events come from it instead. Everyone at the live edge
/// shares one copy (the cheap case is the common one: a crowd watching live costs one sample per tick).</para>
///
/// <para>Single-threaded: replay hosts never run the sim worker (<c>NetGame.StartListenServer</c>), so the per-peer
/// copies, drains and sends below run on the main thread in snapshot order.</para>
/// </summary>
public sealed partial class ServerNet
{
    /// <summary>[T80 F2] Per-viewer replay routing (the relay's DVR). Null on every other host: each call site then pays
    /// one null check.</summary>
    public IReplayPeerRouter? ReplayRouter { get; set; }

    /// <summary>[T80 F2] Relay keys for the getinfo reply (<see cref="BuildServerInfo"/>): a relay host fills in what it
    /// carries. Null on a match server (its <c>vx_relay</c> key comes from <c>sv_relay_address</c>).</summary>
    public Action<Dictionary<string, string>>? RelayInfo { get; set; }

    /// <summary>The source each viewer's last snapshot used (absent = shared), so a switch resends the score blocks.</summary>
    private readonly Dictionary<int, IReplayEntitySource> _relayPeerSource = new();
    private readonly Dictionary<int, ReplayMatchClockGate> _relayPeerClock = new();
    private readonly Dictionary<int, NetEntityState> _relayPeerEntities = new();
    private readonly List<DemoEventPacket> _relayPeerEvents = new();

    // The shared (live) score blocks and gates of this broadcast, restored after a private viewer's snapshot.
    private byte[]? _relaySharedScoreInfo;
    private byte[]? _relaySharedScoreboard;
    private uint _relaySharedScoreInfoHash;
    private int _relaySharedScoreVersion;

    /// <summary>The server tells the client it is watching a replay (a demo replay host or a relay), so the client's
    /// discontinuity-marker gate opens for a REMOTE viewer too (<c>ReplayDiscontinuityPolicy.ViewerAcceptsMarkers</c>).
    /// A live-play server never sets it, so it can never make a player's client blank its effects.</summary>
    private bool AnnouncesReplay => ReplaySource is not null;

    /// <summary>[T80] The relay's timeline messages for its viewers' control bars (<see cref="RelayTimelineWire"/>). Null
    /// on every other host, which then never sends one.</summary>
    public RelayTimelinePublisher? RelayTimeline { get; set; }

    private readonly List<RelayTimelinePacket> _relayTimelinePackets = new();

    /// <summary>[T80] This peer gets the relay timeline message: this host is a relay AND the client asked for it in its
    /// handshake. An older client (no features byte) never does, so it never receives a control byte it does not know.</summary>
    private bool SendsRelayTimeline(PeerState st)
        => RelayTimeline is not null && (st.Features & HandshakeWire.ClientFeatures.RelayTimeline) != 0;

    /// <summary>[T80 F2] The accept's replay flag (after the optional warpzone key, which must then be written even when
    /// empty so the reader can tell the two apart). Bit 0: this host serves a replay. [T80] Bit 1: it will send this
    /// client the relay timeline message (<see cref="HandshakeWire.AcceptFlags"/>); an older client reads bit 0 only.</summary>
    private void WriteAcceptReplayTail(BitWriter w, string warpzoneKey, PeerState st)
    {
        if (!AnnouncesReplay)
        {
            if (warpzoneKey.Length > 0)
                w.WriteString(warpzoneKey);
            return;
        }
        w.WriteString(warpzoneKey);
        HandshakeWire.AcceptFlags flags = HandshakeWire.AcceptFlags.Replay;
        if (SendsRelayTimeline(st))
            flags |= HandshakeWire.AcceptFlags.RelayTimeline;
        w.WriteByte((byte)flags);
    }

    /// <summary>[T80] Each control-bar viewer's timeline state and marker ticks, as <see cref="RelayTimelinePublisher"/>
    /// schedules them (periodic unreliable, changes reliable, rate-capped per viewer). After the per-viewer events of
    /// the same broadcast, so a jump's marker reaches the client before the state that shows the new playhead.</summary>
    private void SendRelayTimelines()
    {
        if (RelayTimeline is not { } publisher)
            return;
        // House rule: new per-broadcast work gets a scope. Nested in server.tick (not listed in TopLevelNodeScopes).
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("relay.timeline");
        double now = WallSeconds;
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || !SendsRelayTimeline(st))
                continue;
            publisher.Collect(st.PeerId, now, _relayTimelinePackets);
            for (int i = 0; i < _relayTimelinePackets.Count; i++)
                SendPacket(st.PeerId, _relayTimelinePackets[i].Data, _relayTimelinePackets[i].Reliable);
            _relayTimelinePackets.Clear();
        }
    }

    /// <summary>[T80 F2] The relay keys of the getinfo reply: <c>vx_relay</c> on a match server that has a relay (the
    /// browser offers "watch on relay"), and what a relay host fills in through <see cref="RelayInfo"/>.</summary>
    private void AddRelayServerInfo(Dictionary<string, string> info)
    {
        string relay = _world.Services.Cvars.GetString("sv_relay_address");
        if (!string.IsNullOrWhiteSpace(relay))
            info["vx_relay"] = relay.Trim();
        RelayInfo?.Invoke(info);
    }

    /// <summary>[T80 F2] The transport peer id of a connected player, or -1 (a bot, or gone). The relay host routes a
    /// viewer's <c>demo_*</c> command to that viewer's timeline by it.</summary>
    public int PeerIdForPlayer(Player? player)
        => player is not null && _byPlayer.TryGetValue(player, out PeerState? st) ? st.PeerId : -1;

    /// <summary>Called once per broadcast after the shared score blocks are chosen: remember them, so a private
    /// viewer's snapshot can swap in its own and the next viewer gets the shared ones back.</summary>
    private void RelayCaptureSharedScores()
    {
        if (ReplayRouter is null)
            return;
        _relaySharedScoreInfo = _replayScoreInfo;
        _relaySharedScoreboard = _replayScoreboard;
        _relaySharedScoreInfoHash = _scoreInfoHash;
        _relaySharedScoreVersion = _scoreVersion;
    }

    /// <summary>
    /// Before one viewer's snapshot: select the score blocks of the source this viewer watches. A viewer who switched
    /// source (detached, or went back live) gets both blocks again, because the two sources' version numbers are
    /// unrelated and could match by accident.
    /// </summary>
    private void RelayBeginPeer(PeerState st)
    {
        if (ReplayRouter is not { } router)
            return;
        IReplayEntitySource? source = router.PrivateSourceFor(st.PeerId);
        _relayPeerSource.TryGetValue(st.PeerId, out IReplayEntitySource? last);
        if (!ReferenceEquals(source, last))
        {
            st.SentScoreInfo = false;
            st.LastScoreVersion = int.MinValue;
            if (source is null)
                _relayPeerSource.Remove(st.PeerId);
            else
                _relayPeerSource[st.PeerId] = source;
        }

        _replayScoreInfo = _relaySharedScoreInfo;
        _replayScoreboard = _relaySharedScoreboard;
        _scoreInfoHash = _relaySharedScoreInfoHash;
        _scoreVersion = _relaySharedScoreVersion;
        if (source is IReplayStateSource rs)
        {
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
    }

    /// <summary>After the per-viewer loop: put the shared blocks back for anything later in the broadcast.</summary>
    private void RelayEndPeers()
    {
        if (ReplayRouter is null)
            return;
        _replayScoreInfo = _relaySharedScoreInfo;
        _replayScoreboard = _relaySharedScoreboard;
        _scoreInfoHash = _relaySharedScoreInfoHash;
        _scoreVersion = _relaySharedScoreVersion;
    }

    /// <summary>
    /// This viewer's entity set when it is not the shared one: a private DVR source's sample, or — on the snapshot
    /// right after the viewer went back live — the shared set with every entity flagged Teleported, so the client
    /// snaps to the live instant instead of interpolating across the jump. Null = the shared set (the normal path).
    /// </summary>
    private IReadOnlyDictionary<int, NetEntityState>? RelayPeerEntities(PeerState st, float now)
    {
        if (ReplayRouter is not { } router)
            return null;
        _relayPeerEntities.Clear();
        if (router.PrivateSourceFor(st.PeerId) is { } source)
        {
            source.CopyEntities(_relayPeerEntities, now);
            return _relayPeerEntities;
        }
        if (!router.TakeTeleport(st.PeerId))
            return null;
        foreach (KeyValuePair<int, NetEntityState> kv in _entityScratch)
        {
            NetEntityState s = kv.Value;
            s.Flags |= NetEntityFlags.Teleported;
            _relayPeerEntities[kv.Key] = s;
        }
        return _relayPeerEntities;
    }

    /// <summary>
    /// The routed form of <see cref="FlushReplayEvents"/>: the shared playback's events to the viewers at the live
    /// edge only, each private source's events to its own viewer, then the router's per-viewer packets (the go-live
    /// jump marker). Returns false when there is no router (the shared path runs).
    /// </summary>
    private bool FlushRoutedReplayEvents()
    {
        if (ReplayRouter is not { } router || ReplaySource is null)
            return false;
        ReplaySource.DrainEvents(_replayEvents);
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null)
                continue;
            if (router.PrivateSourceFor(st.PeerId) is { } source)
            {
                source.DrainEvents(_relayPeerEvents);
                for (int i = 0; i < _relayPeerEvents.Count; i++)
                    SendPacket(st.PeerId, _relayPeerEvents[i].Data, _relayPeerEvents[i].Reliable);
                _relayPeerEvents.Clear();
            }
            else
            {
                for (int i = 0; i < _replayEvents.Count; i++)
                    SendPacket(st.PeerId, _replayEvents[i].Data, _replayEvents[i].Reliable);
            }
            router.DrainPeerPackets(st.PeerId, _relayPeerEvents);
            for (int i = 0; i < _relayPeerEvents.Count; i++)
                SendPacket(st.PeerId, _relayPeerEvents[i].Data, _relayPeerEvents[i].Reliable);
            _relayPeerEvents.Clear();
        }
        _replayEvents.Clear();
        SendRelayTimelines(); // [T80] the control bars' timeline state
        return true;
    }

    /// <summary>
    /// The routed form of the recorded match clock: the shared gate for the viewers at the live edge, a gate per
    /// private viewer (each one's clock is paused, slowed or rewound on its own). Returns false when there is no
    /// router (the shared path runs).
    /// </summary>
    private bool TrySendRoutedMatchState()
    {
        if (ReplayRouter is not { } router || ReplaySource is not IReplayStateSource shared)
            return false;
        byte[]? sharedPacket = shared.RebasedMatchState() is { } rebased
            ? _replayMatchClock.Next(rebased, _world.Time, shared.MatchClockFrozen)
            : null;
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null)
                continue;
            if (router.PrivateSourceFor(st.PeerId) is IReplayStateSource own)
            {
                if (!_relayPeerClock.TryGetValue(st.PeerId, out ReplayMatchClockGate? gate))
                    _relayPeerClock[st.PeerId] = gate = new ReplayMatchClockGate();
                if (own.RebasedMatchState() is { } mine && gate.Next(mine, _world.Time, own.MatchClockFrozen) is { } packet)
                    SendPacket(st.PeerId, packet, reliable: true);
                continue;
            }
            if (_relayPeerClock.Remove(st.PeerId))
            {
                // Back at the live edge: the shared gate may not resend for a second; send the live clock now.
                if (shared.RebasedMatchState() is { } live)
                {
                    var once = new ReplayMatchClockGate();
                    if (once.Next(live, _world.Time, shared.MatchClockFrozen) is { } now)
                        SendPacket(st.PeerId, now, reliable: true);
                }
                continue;
            }
            if (sharedPacket is not null)
                SendPacket(st.PeerId, sharedPacket, reliable: true);
        }
        return true;
    }

    // Per viewer: the source and version of the radar graph it was last sent (a DVR viewer's playback numbers its
    // versions on its own, so a change of source alone is a reason to send).
    private readonly Dictionary<int, (object Source, int Version)> _relayPeerRadar = new();

    /// <summary>
    /// [T80 F2] The routed form of <see cref="TrySendReplayRadarLinks"/>: an Onslaught radar graph per viewer, from the
    /// source that viewer watches, so a rewound viewer does not see the LIVE control-point links over a past picture.
    /// Same cadence as the shared path (every broadcast while non-empty, the empty graph once, reliably). Returns false
    /// when there is no router; <paramref name="handled"/> is then unused, else true when any source had a graph.
    /// </summary>
    private bool TrySendRoutedRadarLinks(out bool handled)
    {
        handled = false;
        if (ReplayRouter is not { } router || ReplaySource is not IReplayStateSource shared)
            return false;
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null)
                continue;
            IReplayStateSource src = router.PrivateSourceFor(st.PeerId) as IReplayStateSource ?? shared;
            if (!src.TryGetState(DemoStateChannel.RadarLinks, out byte[] body, out int version))
                continue;
            handled = true;
            bool empty = DemoStateIndex.RadarLinksEmpty(body);
            bool same = _relayPeerRadar.TryGetValue(st.PeerId, out var last) && ReferenceEquals(last.Source, src)
                && last.Version == version;
            if (empty && same)
                continue;
            _relayPeerRadar[st.PeerId] = (src, version);
            SendPacket(st.PeerId, DemoStateIndex.EncodeRadarLinks(body, ++_radarLinkSequence), reliable: empty);
        }
        if (!handled)
            handled = shared.TryGetState(DemoStateChannel.RadarLinks, out _, out _);
        return true;
    }

    /// <summary>A viewer left: its DVR playback (if any) is released.</summary>
    private void RelayPeerLeft(int peerId)
    {
        if (ReplayRouter is null)
            return;
        ReplayRouter.PeerLeft(peerId);
        RelayTimeline?.PeerLeft(peerId);
        _relayPeerSource.Remove(peerId);
        _relayPeerClock.Remove(peerId);
        _relayPeerRadar.Remove(peerId);
    }
}
