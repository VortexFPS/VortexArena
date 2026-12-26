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
/// needs little: every block is sticky and re-emitted after each keyframe, so the playback holds the state at the new
/// instant and the version change resends it; a seek to before the first block takes the panel down
/// (<see cref="ReplayLiveSend"/>). The send rules and the follow selection are Godot-free and tested
/// (VortexArena.Net.Replay.ReplayLiveSend / ReplayFollowView, DemoRecorderGapsHostTests).</para>
/// </summary>
public sealed partial class ServerNet
{
    // ---- recording ------------------------------------------------------------------------------------------

    /// <summary>The spectator whose view the recording takes: an observer on no team, carrying nothing, following
    /// nobody. Never added to the world.</summary>
    private readonly Player _demoSpectatorView = new() { IsObserver = true };
    private readonly BitWriter _demoLiveWriter = new(2048);
    private readonly DemoPlayerViewRecorder _demoViews = new();
    private readonly List<WaypointSprite> _demoWaypoints = new();

    /// <summary>Called from <see cref="DemoTapAfterScoreboard"/> with the active sink: the mode status block and every
    /// in-game player's HUD, written only when they change (the sink dedups; <see cref="DemoPlayerViewRecorder"/> also
    /// rate-limits the fast-changing fields), tombstones for players who left. The known players are kept across a
    /// sink change, so a leave on that tick still reaches the relay uplink inside the new fan-out.</summary>
    private void RecordDemoLiveState(IDemoSink sink, bool newSink)
    {
        _demoLiveWriter.Reset();
        if (GametypeStatusBlock.Capture(_demoLiveWriter, _world.GameType, _demoSpectatorView, _world.Clients.Players,
                NetIdFor, roundStarted: _world.Rounds is { IsRoundStarted: true }))
            sink.RecordState(DemoStateChannel.GametypeStatus, _demoLiveWriter.WrittenSpan);

        // Onslaught's generator destruction as a free observer gets it (no camera), "none" included.
        if (_world.GameType is Onslaught ons)
        {
            _demoLiveWriter.Reset();
            OnslaughtDestructionWire.Write(_demoLiveWriter, ons.CpCombat.GeneratorDestruction, showCamera: false);
            sink.RecordState(DemoStateChannel.OnslaughtDestruction, _demoLiveWriter.WrittenSpan);
        }

        RecordDemoModeHuds(sink);

        _demoViews.Begin(newSink);
        foreach (Player p in _world.Clients.Players)
            if (!p.IsObserver)
                _demoViews.Player(sink, NetIdFor(p), CapturePlayerView(p), _world.Time);
        _demoViews.End(sink);
    }

    private readonly ModeHudSource _modeHuds = new();
    private readonly HashSet<int> _demoModeHudIds = new();
    private readonly List<int> _demoModeHudGone = new();

    /// <summary>Every racing player's timer / splits / records and every Assault player's role, as they and their
    /// spectators get it live (<see cref="SendModeHud"/>); a tombstone once a player has none.</summary>
    private void RecordDemoModeHuds(IDemoSink sink)
    {
        _demoModeHudGone.Clear();
        _demoModeHudGone.AddRange(_demoModeHudIds);
        if (ModeHudSource.Tracks(_world.GameType))
            foreach (Player p in _world.Clients.Players)
            {
                if (_modeHuds.Capture(_world.GameType, p) is not { } hud)
                    continue;
                int id = NetIdFor(p);
                _demoLiveWriter.Reset();
                _demoLiveWriter.WriteUShort(id);
                hud.Write(_demoLiveWriter);
                sink.RecordState(DemoStateChannel.PlayerModeHud, _demoLiveWriter.WrittenSpan);
                _demoModeHudIds.Add(id);
                _demoModeHudGone.Remove(id);
            }
        foreach (int id in _demoModeHudGone)
        {
            _demoModeHudIds.Remove(id);
            sink.RecordState(DemoStateChannel.PlayerModeHud, DemoLiveState.Tombstone(id));
        }
    }

    /// <summary>Each peer's mode panels (<see cref="ModeHud"/>): its own player's, or the spectated player's, on change. In a
    /// replay, the recorded panels of the player the viewer follows, at its playhead.</summary>
    private void SendModeHud()
    {
        // Nested under the host frame (net.send), so no TopLevelNodeScopes entry.
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("net.modehud");
        bool tracked = ModeHudSource.Tracks(_world.GameType);
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is not { } player)
                continue;
            if (ReplaySource is not null)
            {
                if (ReplayLiveSend.ModeHud(st.ReplayLive ??= new ReplayViewerLive(), ReplayStateFor(st),
                        _replayFollow.Chosen(st.PeerId), _scratchWriter) != ReplayLiveAction.None)
                    SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
                continue;
            }
            ModeHud? hud = tracked ? _modeHuds.Capture(_world.GameType, player.Spectatee ?? player) : null;
            if (hud is null && st.ModeHudSent.Length == 0)
                continue;
            _scratchWriter.Reset();
            _scratchWriter.WriteByte((byte)NetControl.ModeHud);
            (hud ?? new ModeHud()).Write(_scratchWriter);
            if (_scratchWriter.WrittenSpan.SequenceEqual(st.ModeHudSent))
                continue;
            st.ModeHudSent = hud is null ? Array.Empty<byte>() : _scratchWriter.ToArray();
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
    }

    /// <summary>In a replay, the recorded generator destruction at each viewer's playhead. A viewer whose follow this host
    /// owns gets the destruction camera, as a live spectator does; a viewer flying its own replay camera keeps it.</summary>
    private bool TrySendReplayOnslaughtDestruction()
    {
        if (ReplaySource is null)
            return false;
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null)
                continue;
            IReplayStateSource? rs = ReplayStateFor(st);
            bool camera = _replayFollow.Chosen(st.PeerId) != 0 && !_replayFollow.IsOwned(st.PeerId);
            if (ReplayLiveSend.OnslaughtDestruction(st.ReplayLive ??= new ReplayViewerLive(), rs,
                    (rs as IReplayTimeline)?.DiscontinuityGeneration ?? 0, camera, (byte)NetControl.OnslaughtDestruction,
                    _scratchWriter) != ReplayLiveAction.None)
                SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
        return true;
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

    private readonly ReplayFollowTracker _replayFollow = new();
    private readonly List<int> _replayFollowCandidates = new();

    /// <summary>The recorded state this viewer watches: a relay viewer's private DVR playback, else the shared one.
    /// Null when this host is not replaying (or replays a source without state).</summary>
    private IReplayStateSource? ReplayStateFor(PeerState st)
        => ReplayRouter?.PrivateSourceFor(st.PeerId) as IReplayStateSource ?? ReplaySource as IReplayStateSource;

    /// <summary>In a replay, this viewer's recorded mode status block replaces the inert replay world's (whose flags sit
    /// at base and whose counts are empty); with nothing recorded at its playhead, the cleared block, so the panel does
    /// not keep a later state after a seek back (<see cref="ReplayLiveSend.ModeStatus"/>).</summary>
    private bool ReplayModeStatus(PeerState st, bool haveLive)
    {
        if (ReplaySource is null)
            return haveLive;
        ReplayLiveSend.ModeStatus(ReplayStateFor(st), _modeStatusScratch);
        return true;
    }

    /// <summary>In a replay, send each viewer the recorded item-time table at its playhead, rebased onto this clock
    /// (<see cref="ReplayLiveSend.ItemsTime"/>). True whenever this host replays: the replay world's own table is never
    /// sent then.</summary>
    private bool TrySendReplayItemsTime()
    {
        if (ReplaySource is null)
            return false;
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || ReplayStateFor(st) is not { } rs)
                continue;
            if (ReplayLiveSend.ItemsTime(st.ReplayLive ??= new ReplayViewerLive(), rs, _scratchWriter) == ReplayLiveAction.None)
                continue;
            st.LastItemsTimeKey = default; // the live path resends in full if it ever takes over again
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
        return true;
    }

    /// <summary>In a replay, send each viewer the recorded waypoint sprites at its playhead under this host's sequence,
    /// with the live cadence (<see cref="ReplayLiveSend.Waypoints"/>). True whenever this host replays.</summary>
    private bool TrySendReplayWaypoints()
    {
        if (ReplaySource is null)
            return false;
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || ReplayStateFor(st) is not { } rs)
                continue;
            ReplayViewerLive live = st.ReplayLive ??= new ReplayViewerLive();
            ReplayLiveAction act = ReplayLiveSend.Waypoints(live, rs, st.WaypointSequence + 1, _scratchWriter, out bool reliable);
            if (act == ReplayLiveAction.None)
                continue;
            st.WaypointSequence++;
            st.SentVisibleWaypoints = act == ReplayLiveAction.Send && !reliable;
            SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable);
        }
        return true;
    }

    /// <summary>In a replay, send each viewer the recorded ballot at its playhead (<see cref="ReplayLiveSend.MapVote"/>).
    /// True whenever this host replays.</summary>
    private bool TrySendReplayMapVote()
    {
        if (ReplaySource is null)
            return false;
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || ReplayStateFor(st) is not { } rs)
                continue;
            if (ReplayLiveSend.MapVote(st.ReplayLive ??= new ReplayViewerLive(), rs, _world.Time, _scratchWriter)
                != ReplayLiveAction.None)
                SendPacket(st.PeerId, _scratchWriter.WrittenSpan, reliable: true);
        }
        return true;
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
        // Nested under the host frame (not a node-level system, so no TopLevelNodeScopes entry), like net.demo: the
        // per-viewer button edges, and the candidate list only on a +attack press.
        using var _ = VortexArena.Common.Diagnostics.Prof.Sample("net.replayfollow");
        foreach (PeerState st in _peers.Values)
        {
            if (!st.Accepted || st.Player is null || !st.HasLast)
                continue;
            _world.Clients.UpdateObserverFlight(st.Player);
            InputButtons b = st.Last.TypedButtons;
            if (!_replayFollow.OnButtons(st.PeerId, (b & InputButtons.Attack) != 0, (b & InputButtons.Attack2) != 0))
                continue;
            _replayFollowCandidates.Clear();
            ReplayStateFor(st)?.CollectPlayerStateIds(DemoStateChannel.PlayerView, _replayFollowCandidates);
            _replayFollow.Cycle(st.PeerId, _replayFollowCandidates);
        }
    }

    /// <summary>
    /// The recorded HUD of the player this viewer follows, at its playhead, and the owner block's spectatee override
    /// (0 = none: a local replay's own camera owns the follow) — or null (not replaying, following nobody, or the
    /// player has no HUD right now). Rules: <see cref="ReplayFollowView.Select"/>.
    /// </summary>
    private DemoPlayerView? ReplayFollowedView(PeerState st, out int spectatee)
    {
        spectatee = 0;
        return ReplaySource is null ? null : ReplayFollowView.Select(ReplayStateFor(st), _replayFollow, st.PeerId, out spectatee);
    }

    /// <summary>A viewer left: forget whom it followed (the per-peer send gates leave with its PeerState).</summary>
    private void ReplayFollowPeerLeft(int peerId) => _replayFollow.Remove(peerId);
}
