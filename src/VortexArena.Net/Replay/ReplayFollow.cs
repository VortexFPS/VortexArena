using System;
using System.Collections.Generic;
using VortexArena.Net.Demo;

namespace VortexArena.Net.Replay;

/// <summary>
/// [T78 recorder gaps] The viewer → replay host "I am following this recorded player" message
/// (<c>NetControl.ReplayFollow</c>). A replay host or relay needs it to send that player's recorded HUD in the
/// viewer's owner block (<see cref="DemoStateChannel.PlayerView"/>), as a live server sends a spectator the spectatee's.
///
/// <para>Layout, exactly <see cref="Length"/> bytes after the control byte: ushort replay id (0 = nobody), byte flags
/// (bit 0 <see cref="FlagOwned"/>). Anything longer, shorter, with unknown flag bits or an id outside the recorded
/// player range is refused whole (<see cref="TryRead"/>).</para>
///
/// <para>Protocol surface, kept small and gated: the client sends it only to a server whose accept carried the replay
/// flag (<c>ClientNet.ServerAnnouncedReplay</c>), and a host that is not serving a replay ignores it. An older replay
/// host does not know the id and drops it (the server's dispatch ignores unknown control bytes); the viewer then sees
/// no followed HUD, as before. It does not bump the protocol version, which would change BuildParity and orphan every
/// recorded demo (the same rule as <c>NetControl.ReplayChat</c>).</para>
/// </summary>
public static class ReplayFollowWire
{
    /// <summary>Mirror of <c>NetControl.ReplayFollow</c> (checked against the real enum when a replay opens).</summary>
    public const byte ControlReplayFollow = 42;

    /// <summary>Payload bytes after the control byte.</summary>
    public const int Length = 3;

    /// <summary>The viewer's own camera owns the follow (a local replay's spectator camera): the host must not change it
    /// on +attack / +attack2, which in a local replay are the spectator camera's, not a spectate request.</summary>
    public const byte FlagOwned = 1;

    public static void Write(BitWriter w, int replayId, bool owned)
    {
        w.WriteByte(ControlReplayFollow);
        w.WriteUShort(IsFollowableId(replayId) ? replayId : 0);
        w.WriteByte(owned ? FlagOwned : 0);
    }

    /// <summary>Read the payload (the control byte already consumed). False for any malformed or hostile input.</summary>
    public static bool TryRead(ref BitReader r, out int replayId, out bool owned)
    {
        replayId = 0;
        owned = false;
        if (r.Remaining != Length)
            return false;
        int id = r.ReadUShort();
        int flags = r.ReadByte();
        if (r.BadRead || (flags & ~FlagOwned) != 0 || (id != 0 && !IsFollowableId(id)))
            return false;
        replayId = id;
        owned = (flags & FlagOwned) != 0;
        return true;
    }

    /// <summary>A recorded player's id in the replay id space: <see cref="DemoFormat.ReplayPlayerIdOffset"/> + the
    /// recorded id, below <see cref="DemoFormat.LiveEntityIdBase"/> (non-player entities are never followed).</summary>
    public static bool IsFollowableId(int replayId)
        => replayId > DemoFormat.ReplayPlayerIdOffset && replayId < DemoFormat.LiveEntityIdBase;
}

/// <summary>
/// [T78 recorder gaps] Who each replay viewer follows, on the replay host (Godot-free, so its rules are tested). Two
/// ways to choose, as on a live server and in a local replay:
/// <list type="bullet">
///   <item>The viewer says so (<see cref="ReplayFollowWire"/>): a local replay's spectator camera (F, <c>camera_follow</c>)
///   with <see cref="ReplayFollowWire.FlagOwned"/>, or a relay viewer's <c>camera_follow prev|&lt;id&gt;</c>.</item>
///   <item>A viewer that does not own its follow presses +attack / +attack2 (QC ObserverOrSpectatorThink: next player /
///   back to free flight). The live spectate path does this through the server's spectate logic, which a replay world
///   does not run (its observers must never join the recorded match), so the replay host cycles here instead: the
///   relay viewer's +attack, and <c>camera_follow next|none</c>, work as they do on a live server.</item>
/// </list>
/// The followed id survives the player vanishing for a while (a seek before their spawn, a DVR jump): the host reports
/// "not following" while they are absent (<see cref="Resolve"/>) and resumes when they return.
/// </summary>
public sealed class ReplayFollowTracker
{
    private sealed class Viewer
    {
        public int Followed;
        public bool Owned;
        public bool Attack;
        public bool Attack2;
    }

    private readonly Dictionary<int, Viewer> _viewers = new();

    /// <summary>The viewer's own choice (the wire message). <paramref name="owned"/> stops button cycling until the
    /// viewer sends an un-owned choice.</summary>
    public void SetFromViewer(int peerId, int replayId, bool owned)
    {
        Viewer v = Get(peerId);
        v.Followed = ReplayFollowWire.IsFollowableId(replayId) ? replayId : 0;
        v.Owned = owned;
    }

    /// <summary>
    /// One input sample of a viewer's buttons. On a +attack PRESS the follow moves to the next candidate after the
    /// current one (wrapping; the first when following nobody); on a +attack2 press it is dropped. Held buttons do
    /// nothing more. Ignored while the viewer owns its follow. <paramref name="candidates"/> is ascending.
    /// </summary>
    public void OnButtons(int peerId, bool attack, bool attack2, IReadOnlyList<int> candidates)
    {
        if (OnButtons(peerId, attack, attack2))
            Cycle(peerId, candidates);
    }

    /// <summary>
    /// The per-frame half of <see cref="OnButtons(int, bool, bool, IReadOnlyList{int})"/>, which needs no candidate
    /// list: records the buttons, applies a +attack2 press (free flight), and returns true on a +attack press, when the
    /// caller collects the candidates and calls <see cref="Cycle"/>. The replay host collects them only then, not for
    /// every viewer on every frame.
    /// </summary>
    public bool OnButtons(int peerId, bool attack, bool attack2)
    {
        if (!_viewers.TryGetValue(peerId, out Viewer? v))
        {
            if (!attack && !attack2)
                return false; // nothing pressed by a viewer never seen: no entry needed yet
            v = Get(peerId);
        }
        bool attackPressed = attack && !v.Attack;
        bool attack2Pressed = attack2 && !v.Attack2;
        v.Attack = attack;
        v.Attack2 = attack2;
        if (v.Owned)
            return false;
        if (attack2Pressed)
        {
            v.Followed = 0;
            return false;
        }
        return attackPressed;
    }

    /// <summary>Move the viewer's follow to the next of the ascending <paramref name="candidates"/> (wrapping; the first
    /// when following nobody; 0 when there is nobody).</summary>
    public void Cycle(int peerId, IReadOnlyList<int> candidates)
    {
        Viewer v = Get(peerId);
        v.Followed = Next(candidates, v.Followed);
    }

    /// <summary>Whether the viewer's own camera owns its follow (<see cref="ReplayFollowWire.FlagOwned"/>).</summary>
    public bool IsOwned(int peerId) => _viewers.TryGetValue(peerId, out Viewer? v) && v.Owned;

    /// <summary>The id the viewer follows if that player is present now (<paramref name="present"/>), else 0. The choice
    /// itself is kept, so the follow resumes when the player comes back.</summary>
    public int Resolve(int peerId, Func<int, bool> present)
        => _viewers.TryGetValue(peerId, out Viewer? v) && v.Followed != 0 && present(v.Followed) ? v.Followed : 0;

    /// <summary>The stored choice, present or not (diagnostics, tests).</summary>
    public int Chosen(int peerId) => _viewers.TryGetValue(peerId, out Viewer? v) ? v.Followed : 0;

    /// <summary>The viewer left.</summary>
    public void Remove(int peerId) => _viewers.Remove(peerId);

    /// <summary>The next id after <paramref name="current"/> in ascending <paramref name="candidates"/>, wrapping; the first
    /// when <paramref name="current"/> is 0 or gone; 0 when there is nobody.</summary>
    public static int Next(IReadOnlyList<int> candidates, int current)
    {
        if (candidates.Count == 0)
            return 0;
        for (int i = 0; i < candidates.Count; i++)
            if (candidates[i] > current && current != 0)
                return candidates[i];
        return candidates[0];
    }

    private Viewer Get(int peerId)
    {
        if (!_viewers.TryGetValue(peerId, out Viewer? v))
            _viewers[peerId] = v = new Viewer();
        return v;
    }
}
