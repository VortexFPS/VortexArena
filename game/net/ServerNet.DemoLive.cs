using System;
using System.Collections.Generic;
using VortexArena.Common.Framework;
using VortexArena.Common.Gameplay;
using VortexArena.Net;
using VortexArena.Net.Demo;
using VortexArena.Net.Replay;
using BitReader = VortexArena.Net.BitReader;
using BitWriter = VortexArena.Net.BitWriter;
using WaypointSprite = VortexArena.Common.Gameplay.Waypoints.WaypointSprite;

namespace VortexArena.Game.Net;

/// <summary>
/// [T78 recorder gaps, 2026-12-17] The live state a spectator sees that format v3 did not record yet, recorded and
/// replayed (planning/specs/demo-replay-and-spectator.md §18.10, owner decision "record all"): the mode status HUD, the
/// item respawn timers, the waypoint sprites, the map vote, attached damage, and each player's first-person HUD for a
/// viewer who follows them. Kept in its own partial so ServerNet.cs carries one-line call sites only.
///
/// <para><b>Recording</b> taps the same send paths a live spectator is served from, with the SPECTATOR's view (a
/// detached observer stand-in), never one player's private view: the Survival hunter list only once the round is over,
/// the spectator waypoint rule set, the items-time table a spectator gets, a ballot with no own vote. A relay feed is
/// built from the same taps, so it carries nothing a spectator could not see live. The per-player HUD is the exception
/// by design: it is what a live server sends a spectator who follows that player, recorded for every player so the
/// replay viewer can pick any of them.</para>
///
/// <para><b>Replay</b> sends the recorded state at each viewer's own playhead (the shared one, or a relay viewer's DVR),
/// rebased onto this world's clock where it carries absolute times, in place of the inert replay world's own. A seek
/// needs nothing special: every block is sticky and re-emitted after each keyframe, so the playback holds the state at
/// the new instant and the version change resends it.</para>
/// </summary>
public sealed partial class ServerNet
{
    // ---- recording ------------------------------------------------------------------------------------------

    /// <summary>The spectator whose view the recording takes: an observer on no team, carrying nothing, following
    /// nobody. Never added to the world.</summary>
    private readonly Player _demoSpectatorView = new() { IsObserver = true };
    private readonly BitWriter _demoLiveWriter = new(2048);
    private readonly HashSet<int> _demoViewIds = new();
    private readonly HashSet<int> _demoViewIdsNow = new();
    private readonly List<int> _demoViewGone = new();
    private readonly List<WaypointSprite> _demoWaypoints = new();

    /// <summary>Called from <see cref="DemoTapAfterScoreboard"/> with the active sink: the mode status block and every
    /// in-game player's HUD, written only when they change (the sink dedups), tombstones for players who left.</summary>
    private void RecordDemoLiveState(IDemoSink sink, bool newSink)
    {
        if (newSink)
            _demoViewIds.Clear(); // a new recording starts with no players written

        _demoLiveWriter.Reset();
        if (GametypeStatusBlock.Capture(_demoLiveWriter, _world.GameType, _demoSpectatorView, _world.Clients.Players,
                NetIdFor, roundStarted: _world.Rounds is { IsRoundStarted: true }))
            sink.RecordState(DemoStateChannel.GametypeStatus, _demoLiveWriter.WrittenSpan);

        _demoViewIdsNow.Clear();
        foreach (Player p in _world.Clients.Players)
        {
            if (p.IsObserver)
                continue;
            int id = NetIdFor(p);
            _demoViewIdsNow.Add(id);
            _demoLiveWriter.Reset();
            CapturePlayerView(p).Write(_demoLiveWriter, id);
            sink.RecordState(DemoStateChannel.PlayerView, _demoLiveWriter.WrittenSpan);
        }
        _demoViewGone.Clear();
        foreach (int id in _demoViewIds)
            if (!_demoViewIdsNow.Contains(id))
                _demoViewGone.Add(id);
        foreach (int id in _demoViewGone)
            sink.RecordState(DemoStateChannel.PlayerView, DemoLiveState.Tombstone(id));
        _demoViewIds.Clear();
        _demoViewIds.UnionWith(_demoViewIdsNow);
    }

    /// <summary>The HUD fields <see cref="WriteOwnerState"/> sends a player about themselves, from the same sources.</summary>
    private DemoPlayerView CapturePlayerView(Player p)
    {
        ResolveOwnerWeaponRings(p,
            out float charge, out float chargePool, out float clipLoad, out float clipSize,
            out float hagarLoad, out float hagarLoadMax, out float mineCount, out float mineLimit, out float arcHeat);
        WeaponSlotState held = p.WeaponState(new WeaponSlot(0));
        return new DemoPlayerView
        {
            Health = (int)p.Health,
            Armor = (int)p.ArmorValue,
            WeaponId = held.State == WeaponFireState.InUse ? HeldWeaponId(p) : p.ActiveWeaponId,
            RespawnTime = p.RespawnTimeStat,
            PressedKeys = p.PressedKeys,
            Rings = new OwnerWeaponRings
            {
                VortexCharge = charge, VortexChargePool = chargePool,
                ClipLoad = clipLoad, ClipSize = clipSize,
                HagarLoad = hagarLoad, HagarLoadMax = hagarLoadMax,
                MineCount = mineCount, MineLimit = mineLimit,
                ArcHeat = arcHeat,
            },
            Inventory = new OwnerInventory
            {
                Shells = p.GetResource(ResourceType.Shells),
                Bullets = p.GetResource(ResourceType.Bullets),
                Rockets = p.GetResource(ResourceType.Rockets),
                Cells = p.GetResource(ResourceType.Cells),
                Fuel = p.GetResource(ResourceType.Fuel),
                WeaponBits = p.OwnedWeaponSet.Bits,
                UnlimitedAmmo = p.UnlimitedAmmo,
                ItemFlags = p.Items,
            },
        };
    }

    /// <summary>The item respawn table as a spectator gets it (QC sends spectators the full table in every tier but 0).
    /// Called at the top of <see cref="SendItemsTime"/>, so it records with or without connected peers.</summary>
    private void RecordDemoItemsTime()
    {
        if (DemoSink is not { } sink)
            return;
        _demoLiveWriter.Reset();
        _demoLiveWriter.WriteByte((byte)NetControl.ItemsTime);
        if (Mutators.ByName("itemstime") is not ItemstimeMutator { IsEnabled: true } itm)
        {
            _demoLiveWriter.WriteByte(0); // off: tier 0, no table (the panel hides)
            _demoLiveWriter.WriteByte(0);
        }
        else
        {
            IReadOnlyDictionary<string, float> times = itm.CurrentTimes;
            int n = Math.Min(times.Count, 255);
            _demoLiveWriter.WriteByte((byte)Math.Clamp(itm.Tier, 0, 2));
            _demoLiveWriter.WriteByte((byte)n);
            foreach (KeyValuePair<string, float> kv in times)
            {
                if (n-- == 0)
                    break;
                _demoLiveWriter.WriteString(kv.Key);
                _demoLiveWriter.WriteFloat(kv.Value);
            }
        }
        sink.RecordState(DemoStateChannel.ItemsTime, _demoLiveWriter.WrittenSpan);
    }

    /// <summary>The waypoint sprites a spectator sees (the live visibility rules, with the observer stand-in as the
    /// viewer), as the Waypoints body after the per-peer sequence. Called from <see cref="SendWaypoints"/> once the
    /// gametype's objective sprites are collected.</summary>
    private void RecordDemoWaypoints(IEnumerable<WaypointSprite> persistent, List<WaypointSprite> objectives, float now)
    {
        if (DemoSink is not { } sink)
            return;
        _demoWaypoints.Clear();
        foreach (WaypointSprite wp in persistent)
            if (WaypointVisible(wp, _demoSpectatorView) && _demoWaypoints.Count < 255)
                _demoWaypoints.Add(wp);
        foreach (WaypointSprite wp in objectives)
            if (WaypointVisible(wp, _demoSpectatorView) && _demoWaypoints.Count < 255)
                _demoWaypoints.Add(wp);
        bool anyPinging = false;
        foreach (WaypointSprite wp in _demoWaypoints)
            anyPinging |= VortexArena.Common.Gameplay.Waypoints.WaypointSprites.IsPinging(wp);
        _demoLiveWriter.Reset();
        // Not `now` unconditionally: a static sprite set must stay byte-identical so the sink dedups it.
        _demoLiveWriter.WriteFloat(DemoLiveState.WaypointsRecordTime(now, anyPinging));
        _demoLiveWriter.WriteByte((byte)_demoWaypoints.Count);
        foreach (WaypointSprite wp in _demoWaypoints)
            WriteWaypointEntry(_demoLiveWriter, wp, _demoSpectatorView, now);
        sink.RecordState(DemoStateChannel.Waypoints, _demoLiveWriter.WrittenSpan);
    }

    /// <summary>The ballot a spectator sees (no own vote): the packet <see cref="SendMapVote"/> just built with its own
    /// vote field still at −1, before it stamps each peer's.</summary>
    private void RecordDemoMapVote(ReadOnlySpan<byte> packetWithoutOwnVote)
        => DemoSink?.RecordState(DemoStateChannel.MapVote, packetWithoutOwnVote);

    // ---- replay: the recorded state per viewer ----------------------------------------------------------------

    /// <summary>Per-viewer send gates for the recorded live state (on <c>PeerState.ReplayLive</c>, so they leave with the
    /// peer). Each gate remembers the source identity and the version last sent, because a DVR viewer's playback and
    /// a relinked relay's numbers start over.</summary>
    private sealed class ReplayPeerLive
    {
        public (object? Source, int Version) ItemsTime;
        public double ItemsTimeOffset;
        public (object? Source, int Version) Waypoints;
        public (object? Source, int Version) MapVote;
        public float MapVoteNextSend;
    }

    /// <summary>Resend a rebased timer table at most this often while the clock offset slides (paused or slowed
    /// replay): a countdown off by up to this much is invisible at the HUD's one-second resolution.</summary>
    private const double ReplayItemsTimeDrift = 0.25;

    private readonly ReplayFollowTracker _replayFollow = new();
    private readonly List<int> _replayFollowCandidates = new();

    /// <summary>The recorded state this viewer watches: a relay viewer's private DVR playback, else the shared one.
    /// Null when this host is not replaying (or replays a source without state).</summary>
    private IReplayStateSource? ReplayStateFor(PeerState st)
        => ReplayRouter?.PrivateSourceFor(st.PeerId) as IReplayStateSource ?? ReplaySource as IReplayStateSource;

    /// <summary>In a replay, this viewer's recorded mode status block replaces the inert replay world's (whose flags sit
    /// at base and whose counts are empty). With nothing recorded (a v2 or older v3 demo, an untracked mode), the
    /// replay sends none rather than the replay world's misleading one.</summary>
    private bool ReplayModeStatus(PeerState st, bool haveLive)
    {
        if (ReplaySource is null)
            return haveLive;
        _modeStatusScratch.Reset();
        if (ReplayStateFor(st) is not { } rs || !rs.TryGetState(DemoStateChannel.GametypeStatus, out byte[] block, out _))
            return false;
        _modeStatusScratch.WriteBytes(block);
        return true;
    }

    /// <summary>In a replay, send each viewer the recorded item-time table at its playhead, rebased onto this clock.
    /// Returns false when nothing recorded one (the replay world's own table goes out, as before).</summary>
    private bool TrySendReplayItemsTime()
    {
        if (ReplaySource is not IReplayStateSource shared)
            return false;
        bool any = shared.TryGetState(DemoStateChannel.ItemsTime, out _, out _);
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || ReplayStateFor(st) is not { } rs
                || !rs.TryGetState(DemoStateChannel.ItemsTime, out byte[] block, out int version))
                continue;
            any = true;
            ReplayPeerLive live = st.ReplayLive ??= new ReplayPeerLive();
            double offset = rs.ReplayClockOffset;
            bool same = ReferenceEquals(live.ItemsTime.Source, rs.StateIdentity) && live.ItemsTime.Version == version;
            if (same && Math.Abs(offset - live.ItemsTimeOffset) < ReplayItemsTimeDrift)
                continue;
            if (DemoLiveState.RebaseItemsTime(block, offset) is not { } packet)
                continue;
            live.ItemsTime = (rs.StateIdentity, version);
            live.ItemsTimeOffset = offset;
            st.ItemsTimeKey = ""; // the live path resends in full if it ever takes over again
            SendPacket(st.PeerId, packet, reliable: true);
        }
        return any;
    }

    /// <summary>A waypoint body with no sprites: time 0, count 0.</summary>
    private static readonly byte[] EmptyWaypointsBody = new byte[4 + 1];

    /// <summary>In a replay, send each viewer the recorded waypoint sprites at its playhead under this host's sequence,
    /// with the live cadence: every broadcast while any are shown (moving carriers), the empty set once, reliably.</summary>
    private bool TrySendReplayWaypoints()
    {
        if (ReplaySource is not IReplayStateSource shared)
            return false;
        bool any = shared.TryGetState(DemoStateChannel.Waypoints, out _, out _);
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || ReplayStateFor(st) is not { } rs)
                continue;
            ReplayPeerLive live = st.ReplayLive ??= new ReplayPeerLive();
            if (!rs.TryGetState(DemoStateChannel.Waypoints, out byte[] body, out int version))
            {
                // The playhead is before any recorded sprite set (a seek back to the warmup): clear what this viewer
                // was shown, once.
                if (live.Waypoints.Source is not null && st.SentVisibleWaypoints
                    && DemoLiveState.EncodeWaypoints(EmptyWaypointsBody, st.WaypointSequence + 1, 0.0) is { } clear)
                {
                    st.WaypointSequence++;
                    st.SentVisibleWaypoints = false;
                    SendPacket(st.PeerId, clear, reliable: true);
                }
                live.Waypoints = (null, 0);
                continue;
            }
            any = true;
            bool empty = DemoLiveState.WaypointsEmpty(body);
            bool same = ReferenceEquals(live.Waypoints.Source, rs.StateIdentity) && live.Waypoints.Version == version;
            if (empty && same)
                continue;
            if (DemoLiveState.EncodeWaypoints(body, st.WaypointSequence + 1, rs.ReplayClockOffset) is not { } packet)
                continue;
            st.WaypointSequence++;
            live.Waypoints = (rs.StateIdentity, version);
            st.SentVisibleWaypoints = !empty;
            SendPacket(st.PeerId, packet, reliable: empty);
        }
        return any;
    }

    /// <summary>In a replay, send each viewer the recorded ballot at its playhead: at once on a change, then about twice
    /// a second while it shows (the live cadence, which also re-stamps the rebased deadline as the clock offset slides).</summary>
    private bool TrySendReplayMapVote()
    {
        if (ReplaySource is not IReplayStateSource shared)
            return false;
        bool any = shared.TryGetState(DemoStateChannel.MapVote, out _, out _);
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || ReplayStateFor(st) is not { } rs)
                continue;
            ReplayPeerLive live = st.ReplayLive ??= new ReplayPeerLive();
            if (!rs.TryGetState(DemoStateChannel.MapVote, out byte[] block, out int version))
            {
                // The playhead is before any recorded ballot (a seek back from the intermission): take down the one
                // this viewer was shown, once.
                if (live.MapVote.Source is not null)
                {
                    live.MapVote = (null, 0);
                    SendPacket(st.PeerId, DemoLiveState.HiddenMapVote(), reliable: true);
                }
                continue;
            }
            any = true;
            bool same = ReferenceEquals(live.MapVote.Source, rs.StateIdentity) && live.MapVote.Version == version;
            if (same && (DemoLiveState.MapVoteHidden(block) || _world.Time < live.MapVoteNextSend))
                continue;
            if (DemoLiveState.RebaseMapVote(block, rs.ReplayClockOffset) is not { } packet)
                continue;
            live.MapVote = (rs.StateIdentity, version);
            live.MapVoteNextSend = _world.Time + 0.5f;
            SendPacket(st.PeerId, packet, reliable: true);
        }
        return any;
    }

    // ---- replay: following a recorded player -----------------------------------------------------------------

    /// <summary>A viewer said whom it follows (<see cref="NetControl.ReplayFollow"/>). Ignored unless this host replays.</summary>
    private void HandleReplayFollow(int peerId, ref BitReader r)
    {
        if (ReplaySource is null || !_peers.TryGetValue(peerId, out PeerState? st) || !st.Accepted)
            return;
        if (ReplayFollowWire.TryRead(ref r, out int replayId, out bool owned))
            _replayFollow.SetFromViewer(peerId, replayId, owned);
    }

    /// <summary>
    /// The replay host's stand-in for the live spectate controls (StepWorld runs it where a live server drives observer
    /// joins, which a replay must never do): +attack follows the next recorded player that has a HUD, +attack2 goes
    /// back to free flight. Viewers whose own camera owns the follow (a local replay) are left alone.
    /// </summary>
    private void DriveReplayFollowButtons()
    {
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || !st.HasLast)
                continue;
            InputButtons b = st.Last.TypedButtons;
            _replayFollowCandidates.Clear();
            ReplayStateFor(st)?.CollectPlayerStateIds(DemoStateChannel.PlayerView, _replayFollowCandidates);
            _replayFollow.OnButtons(st.PeerId, (b & InputButtons.Attack) != 0, (b & InputButtons.Attack2) != 0,
                _replayFollowCandidates);
        }
    }

    /// <summary>
    /// The recorded HUD of the player this viewer follows, at its playhead, and that player's replay id for the owner
    /// block's spectatee field — or null and 0 (not replaying, following nobody, or the player has no HUD right now).
    /// </summary>
    private DemoPlayerView? ReplayFollowedView(PeerState st, out int followedId)
    {
        followedId = 0;
        if (ReplaySource is null || ReplayStateFor(st) is not { } rs)
            return null;
        // The choice stands while the player is absent (a seek before their spawn, a DVR jump): the owner block says
        // "observing" until they are back (ReplayFollowTracker.Resolve's rule, without its per-call closure).
        int id = _replayFollow.Chosen(st.PeerId);
        if (id == 0 || !rs.TryGetPlayerState(DemoStateChannel.PlayerView, id, out byte[] block, out _)
            || !DemoPlayerView.TryRead(block, out _, out DemoPlayerView view))
            return null;
        // Recorded respawn countdown onto this world's clock (the client counts it down against its server time).
        view.RespawnTime = DemoLiveState.RebaseSigned(view.RespawnTime, rs.ReplayClockOffset);
        followedId = id;
        return view;
    }

    /// <summary>A viewer left: forget whom it followed (the per-peer send gates leave with its PeerState).</summary>
    private void ReplayFollowPeerLeft(int peerId) => _replayFollow.Remove(peerId);
}
