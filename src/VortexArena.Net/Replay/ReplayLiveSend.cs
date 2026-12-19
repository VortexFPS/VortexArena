using System;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Replay;

/// <summary>[T78 recorder gaps] What a per-viewer send produced: nothing, the recorded state, or the packet that takes
/// down what the viewer was shown (the playhead moved to before the first recorded block).</summary>
public enum ReplayLiveAction : byte
{
    None,
    Send,
    Clear,
}

/// <summary>
/// [T78 recorder gaps] One replay viewer's send gates for the recorded live state (item timers, waypoint sprites, map
/// vote). Each remembers the source identity and the version last sent, because a DVR viewer's playback and a relinked
/// relay's number their versions from 1 again. Lives on the replay host's per-peer state and leaves with the peer.
/// </summary>
public sealed class ReplayViewerLive
{
    internal (object? Source, int Version) ItemsTime;
    internal double ItemsTimeOffset;
    internal (object? Source, int Version) Waypoints;
    internal bool WaypointsShown;
    internal (object? Source, int Version) MapVote;
    internal double MapVoteNextSend;
    internal (object? Source, int Version, int Player) ModeHud;
    internal double ModeHudOffset;
    internal (object? Source, int Version, int Generation, bool Camera) OnslaughtDestruction;
}

/// <summary>
/// [T78 recorder gaps] The replay host's per-viewer send rules for the recorded item timers, waypoint sprites and map
/// vote, Godot-free so they are tested (ServerNet.DemoLive.cs loops its peers and sends what these write). Each call
/// writes at most one packet into the host's reused writer (no allocation per viewer per broadcast) and says what it
/// is; the caller sends <c>into.WrittenSpan</c>.
///
/// <para>In a replay the inert replay world's own timers, sprites and ballot never go out: its items never get picked
/// up, its flags sit at base and it runs no vote, so they would contradict the recording. A demo without these
/// channels (v2, older v3) simply shows none. When the playhead moves to before the first recorded block (a seek back,
/// a DVR jump into the start of a relay buffer), a viewer who was shown one gets the packet that takes it down, once.</para>
/// </summary>
public static class ReplayLiveSend
{
    /// <summary>Resend a rebased timer table at most this often while the clock offset slides (paused or slowed
    /// replay): a countdown off by up to this much is invisible at the HUD's one-second resolution.</summary>
    public const double ItemsTimeDrift = 0.25;

    /// <summary>The live map-vote cadence: the ballot is resent about twice a second while it shows (which also
    /// re-stamps the rebased deadline as the clock offset slides).</summary>
    public const double MapVoteResend = 0.5;

    /// <summary>The item respawn table at the viewer's playhead, rebased onto the replay clock.</summary>
    public static ReplayLiveAction ItemsTime(ReplayViewerLive v, IReplayStateSource rs, BitWriter into)
    {
        into.Reset();
        if (!rs.TryGetState(DemoStateChannel.ItemsTime, out byte[] block, out int version))
        {
            if (v.ItemsTime.Source is null)
                return ReplayLiveAction.None;
            v.ItemsTime = (null, 0);
            DemoLiveState.WriteClearedItemsTime(into);
            return ReplayLiveAction.Clear;
        }
        double offset = rs.ReplayClockOffset;
        bool same = ReferenceEquals(v.ItemsTime.Source, rs.StateIdentity) && v.ItemsTime.Version == version;
        if (same && Math.Abs(offset - v.ItemsTimeOffset) < ItemsTimeDrift)
            return ReplayLiveAction.None;
        if (!DemoLiveState.TryWriteItemsTime(into, block, offset))
            return ReplayLiveAction.None;
        v.ItemsTime = (rs.StateIdentity, version);
        v.ItemsTimeOffset = offset;
        return ReplayLiveAction.Send;
    }

    /// <summary>
    /// The waypoint sprites at the viewer's playhead under <paramref name="sequence"/> (the viewer's next waypoint
    /// sequence; the caller advances it when this returns anything but None). The live cadence: every broadcast while
    /// any sprite shows (carriers move), the empty set once. <paramref name="reliable"/>: the empty set (and the clear)
    /// go reliably, as live.
    /// </summary>
    public static ReplayLiveAction Waypoints(ReplayViewerLive v, IReplayStateSource rs, uint sequence, BitWriter into,
        out bool reliable)
    {
        into.Reset();
        reliable = true;
        if (!rs.TryGetState(DemoStateChannel.Waypoints, out byte[] body, out int version))
        {
            bool wasShown = v.Waypoints.Source is not null && v.WaypointsShown;
            v.Waypoints = (null, 0);
            v.WaypointsShown = false;
            if (!wasShown)
                return ReplayLiveAction.None;
            DemoLiveState.TryWriteWaypoints(into, EmptyWaypointsBody, sequence, 0.0);
            return ReplayLiveAction.Clear;
        }
        bool empty = DemoLiveState.WaypointsEmpty(body);
        bool same = ReferenceEquals(v.Waypoints.Source, rs.StateIdentity) && v.Waypoints.Version == version;
        if (empty && same)
            return ReplayLiveAction.None;
        if (!DemoLiveState.TryWriteWaypoints(into, body, sequence, rs.ReplayClockOffset))
            return ReplayLiveAction.None;
        v.Waypoints = (rs.StateIdentity, version);
        v.WaypointsShown = !empty;
        reliable = empty;
        return ReplayLiveAction.Send;
    }

    /// <summary>The ballot at the viewer's playhead: at once on a change, then every <see cref="MapVoteResend"/> while
    /// it shows. <paramref name="now"/> is the replay host's clock.</summary>
    public static ReplayLiveAction MapVote(ReplayViewerLive v, IReplayStateSource rs, double now, BitWriter into)
    {
        into.Reset();
        if (!rs.TryGetState(DemoStateChannel.MapVote, out byte[] block, out int version))
        {
            if (v.MapVote.Source is null)
                return ReplayLiveAction.None;
            v.MapVote = (null, 0);
            DemoLiveState.WriteHiddenMapVote(into);
            return ReplayLiveAction.Clear;
        }
        bool same = ReferenceEquals(v.MapVote.Source, rs.StateIdentity) && v.MapVote.Version == version;
        if (same && (DemoLiveState.MapVoteHidden(block) || now < v.MapVoteNextSend))
            return ReplayLiveAction.None;
        if (!DemoLiveState.TryWriteMapVote(into, block, rs.ReplayClockOffset))
            return ReplayLiveAction.None;
        v.MapVote = (rs.StateIdentity, version);
        v.MapVoteNextSend = now + MapVoteResend;
        return ReplayLiveAction.Send;
    }

    /// <summary>
    /// The mode status block to splice into the viewer's snapshot: the recorded one at its playhead, or the cleared block
    /// when nothing is recorded there (a seek to before the first one, or a demo without the channel), so the panel never
    /// keeps a later state and never shows the inert replay world's. The snapshot's hash gate sends either once.
    /// </summary>
    public static void ModeStatus(IReplayStateSource? rs, BitWriter into)
    {
        into.Reset();
        if (rs is not null && rs.TryGetState(DemoStateChannel.GametypeStatus, out byte[] block, out _))
            into.WriteBytes(block);
        else
            GametypeStatusBlock.WriteCleared(into);
    }

    /// <summary>Resend the mode panels when the clock offset slid this far (a paused or slowed replay): the lap timer shows
    /// hundredths, so it is re-anchored on every tick that moves it.</summary>
    public const double ModeHudDrift = 0.005;

    /// <summary>The followed player's Race / CTS / Assault panels (<see cref="ModeHud"/>) at the viewer's playhead, or the
    /// empty block once when the viewer stops following or the player has none there. <paramref name="followed"/> is a
    /// replay id, 0 = nobody.</summary>
    public static ReplayLiveAction ModeHud(ReplayViewerLive v, IReplayStateSource? rs, int followed, BitWriter into)
    {
        into.Reset();
        if (rs is null || followed == 0
            || !rs.TryGetPlayerState(DemoStateChannel.PlayerModeHud, followed, out byte[] block, out int version))
        {
            if (v.ModeHud.Source is null)
                return ReplayLiveAction.None;
            v.ModeHud = default;
            into.WriteByte(Net.ModeHud.Control);
            new ModeHud().Write(into);
            return ReplayLiveAction.Clear;
        }
        double offset = rs.ReplayClockOffset;
        if (ReferenceEquals(v.ModeHud.Source, rs.StateIdentity) && v.ModeHud.Version == version
            && v.ModeHud.Player == followed && Math.Abs(offset - v.ModeHudOffset) < ModeHudDrift)
            return ReplayLiveAction.None;
        if (DemoLiveState.ReadModeHud(block) is not { } hud)
            return ReplayLiveAction.None;
        into.WriteByte(Net.ModeHud.Control);
        hud.Write(into, offset);
        v.ModeHud = (rs.StateIdentity, version, followed);
        v.ModeHudOffset = offset;
        return ReplayLiveAction.Send;
    }

    /// <summary>
    /// Onslaught's generator destruction at the viewer's playhead, under <paramref name="control"/>. The client runs the
    /// sequence itself from the start time, at the playhead's pace, so it is sent on a change and again after each seek
    /// (<paramref name="generation"/>, the timeline's discontinuity count), never while the clock offset merely slides:
    /// that would restart it. <paramref name="camera"/>: the viewer spectates a player the way a live spectator does.
    /// </summary>
    public static ReplayLiveAction OnslaughtDestruction(ReplayViewerLive v, IReplayStateSource? rs, int generation,
        bool camera, byte control, BitWriter into)
    {
        into.Reset();
        VortexArena.Common.Gameplay.OnslaughtDestruction? state = null;
        bool have = false;
        int version = 0;
        if (rs is not null && rs.TryGetState(DemoStateChannel.OnslaughtDestruction, out byte[] block, out version))
        {
            var r = new BitReader(block);
            have = OnslaughtDestructionWire.TryRead(ref r, out state, out _);
        }
        if (!have)
        {
            if (v.OnslaughtDestruction.Source is null)
                return ReplayLiveAction.None;
            v.OnslaughtDestruction = default;
            into.WriteByte(control);
            OnslaughtDestructionWire.Write(into, null, false);
            return ReplayLiveAction.Clear;
        }
        var gate = (Source: (object?)rs!.StateIdentity, version, generation, camera && state is not null);
        if (ReferenceEquals(gate.Source, v.OnslaughtDestruction.Source) && gate.Equals(v.OnslaughtDestruction))
            return ReplayLiveAction.None;
        v.OnslaughtDestruction = gate;
        if (state is { } d)
            state = d with { Time = (float)(d.Time + rs.ReplayClockOffset) };
        into.WriteByte(control);
        OnslaughtDestructionWire.Write(into, state, gate.Item4);
        return ReplayLiveAction.Send;
    }

    /// <summary>A waypoint body with no sprites: time 0, count 0.</summary>
    private static readonly byte[] EmptyWaypointsBody = new byte[4 + 1];
}

/// <summary>
/// [T78 recorder gaps] What a replay viewer's owner block carries for the player it follows: that player's recorded HUD
/// at the viewer's playhead (respawn countdown rebased onto the replay clock), and the spectatee field.
/// </summary>
public static class ReplayFollowView
{
    /// <summary>
    /// The recorded HUD of the player <paramref name="peerId"/> follows, or null (following nobody, or the player has no
    /// HUD right now: a seek before their spawn, a DVR jump; the choice itself stands and resumes when they are back).
    /// <paramref name="spectatee"/> is the owner block's spectatee override: the followed id when the HOST owns the
    /// follow (a relay or remote viewer cycling with +attack or <c>camera_follow</c>, who then sees the player as a live
    /// spectator does), 0 when the viewer's own camera owns it (a local replay's spectator camera, which stays a free
    /// observer: crosshair, name tags and movement keep working as they did; the client binds the HUD to the owner
    /// block itself, see NetGame.Replay.cs).
    /// </summary>
    public static DemoPlayerView? Select(IReplayStateSource? rs, ReplayFollowTracker follow, int peerId, out int spectatee)
    {
        spectatee = 0;
        if (rs is null)
            return null;
        int id = follow.Chosen(peerId);
        if (id == 0 || !rs.TryGetPlayerState(DemoStateChannel.PlayerView, id, out byte[] block, out _)
            || !DemoPlayerView.TryRead(block, out _, out DemoPlayerView view))
            return null;
        // The recorded respawn countdown onto this world's clock (the client counts it down against its server time).
        view.RespawnTime = DemoLiveState.RebaseSigned(view.RespawnTime, rs.ReplayClockOffset);
        if (!follow.IsOwned(peerId))
            spectatee = id;
        return view;
    }
}
