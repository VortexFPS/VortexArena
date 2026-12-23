using System;
using System.Buffers.Binary;

namespace VortexArena.Net.Demo;

/// <summary>
/// [T78 recorder gaps] One recorded player's first-person HUD: the owner-block fields a live server sends a spectator
/// who follows that player (QC SpectateCopy copies health, armor, ammo, weapons and pressed keys onto the follower;
/// the port's owner block then carries them). Recorded per player into <see cref="DemoStateChannel.PlayerView"/>, so a
/// replay or relay viewer who follows someone sees that player's HUD, as live.
///
/// <para>Fixed layout after the key (<see cref="DemoLiveState.PlayerViewBodyBytes"/>): short health, short armor,
/// short held weapon id, float respawn-time stat (absolute on the recording's clock, negated while respawning, 0 while
/// alive), ushort pressed keys, then <see cref="OwnerWeaponRings"/> and <see cref="OwnerInventory"/> in their own wire
/// layouts. Not recorded: accuracy (a per-owner stat the live spectator path does not copy), view punch and the speed
/// multiplier (prediction and the player's own eye only), the view-location trigger (map trigger ids).</para>
/// </summary>
public struct DemoPlayerView
{
    public int Health;
    public int Armor;
    public int WeaponId;
    public float RespawnTime;
    public int PressedKeys;
    public OwnerWeaponRings Rings;
    public OwnerInventory Inventory;

    /// <summary>Append the keyed block: ushort recorded net id, then the fixed body.</summary>
    public readonly void Write(BitWriter w, int netId)
    {
        w.WriteUShort(netId);
        w.WriteShort(Math.Clamp(Health, short.MinValue, short.MaxValue));
        w.WriteShort(Math.Clamp(Armor, short.MinValue, short.MaxValue));
        w.WriteShort(Math.Clamp(WeaponId, short.MinValue, short.MaxValue));
        w.WriteFloat(RespawnTime);
        w.WriteUShort(PressedKeys);
        Rings.Write(w);
        Inventory.Write(w);
    }

    /// <summary>Read a keyed block written by <see cref="Write"/>. False for a tombstone, a wrong length, or any
    /// non-finite float (a demo is an untrusted file, and these values reach the viewer's HUD math).</summary>
    public static bool TryRead(ReadOnlySpan<byte> block, out int netId, out DemoPlayerView view)
    {
        view = default;
        netId = 0;
        if (block.Length != DemoLiveState.PlayerViewBlockBytes)
            return false;
        var r = new BitReader(block);
        netId = r.ReadUShort();
        view.Health = (short)r.ReadShort();
        view.Armor = (short)r.ReadShort();
        view.WeaponId = (short)r.ReadShort();
        view.RespawnTime = r.ReadFloat();
        view.PressedKeys = r.ReadUShort();
        view.Rings = OwnerWeaponRings.Read(ref r);
        view.Inventory = OwnerInventory.Read(ref r);
        return !r.BadRead && r.Remaining == 0 && netId != 0 && AllFinite(view);
    }

    private static bool AllFinite(in DemoPlayerView v)
        => float.IsFinite(v.RespawnTime)
           && float.IsFinite(v.Rings.VortexCharge) && float.IsFinite(v.Rings.VortexChargePool)
           && float.IsFinite(v.Rings.ClipLoad) && float.IsFinite(v.Rings.ClipSize)
           && float.IsFinite(v.Rings.HagarLoad) && float.IsFinite(v.Rings.HagarLoadMax)
           && float.IsFinite(v.Rings.MineCount) && float.IsFinite(v.Rings.MineLimit)
           && float.IsFinite(v.Rings.ArcHeat)
           && float.IsFinite(v.Inventory.Shells) && float.IsFinite(v.Inventory.Bullets)
           && float.IsFinite(v.Inventory.Rockets) && float.IsFinite(v.Inventory.Cells)
           && float.IsFinite(v.Inventory.Fuel);
}

/// <summary>
/// [T78 recorder gaps] The decode layer for the state channels added 2026-12-17 (<see cref="DemoStateChannel.GametypeStatus"/>
/// to <see cref="DemoStateChannel.PlayerView"/>): their exact structure (a demo is untrusted input, checked before a
/// block ever reaches a viewer), the per-player key, the player-id remap of the mode status block, and the time
/// rebase of the blocks that carry absolute recording-clock times. Like <see cref="DemoStateIndex"/>, it patches
/// recorded bytes in place rather than decoding and re-encoding them, so a replay sends what the match sent.
///
/// <para>Layouts (the live senders in <c>ServerNet</c> write the same bytes):</para>
/// <code>
/// ItemsTime (whole packet): byte control 20, byte tier (0..2), byte n, n × (string item, float time)
///   times: > 0 absolute respawn time, &lt; 0 "a copy is up now" (−absolute), 0 everything up, −1 reset
/// Waypoints (body after control + uint sequence): float time, byte n, n × (int id, float x y z, byte team,
///   string sprite, byte radar (bit 7: + int ping sequence), byte r g b, float health, float fade, byte helpme,
///   float maxDistance, bool hideable)
/// MapVote (whole packet): byte control 22, bool showing, bool finished, bool gametypeVote, bool detail,
///   float sampleTime, float deadline (−1 none), short winner, short ownVote (−1 recorded), bool abstain, byte n,
///   n × (string map, short votes, bool available, string suggester)
/// PlayerView (keyed): ushort netId + DemoPlayerView body, or ushort netId alone (tombstone)
/// PlayerModeHud (keyed): ushort netId + ModeHud block, or ushort netId alone (tombstone)
/// OnslaughtDestruction: OnslaughtDestructionWire body (no camera)
/// </code>
/// </summary>
public static class DemoLiveState
{
    /// <summary>Mirrors of <c>NetControl.Waypoints</c> / <c>ItemsTime</c> / <c>MapVote</c> (checked against the real enum
    /// when a replay opens, like <see cref="DemoEventIndex"/>'s mirrors).</summary>
    public const byte ControlWaypoints = 19;
    public const byte ControlItemsTime = 20;
    public const byte ControlMapVote = 22;

    /// <summary>The PlayerView body after its ushort key (see <see cref="DemoPlayerView"/>).</summary>
    public const int PlayerViewBodyBytes = 2 + 2 + 2 + 4 + 2 + 9 * 4 + (5 * 4 + 4 + 4 + 1 + 4);

    /// <summary>A whole keyed PlayerView block.</summary>
    public const int PlayerViewBlockBytes = 2 + PlayerViewBodyBytes;

    /// <summary>The MapVote packet's sample-time and deadline offsets (control byte + four bools first).</summary>
    public const int MapVoteTimeOffset = 1 + 4;
    public const int MapVoteDeadlineOffset = MapVoteTimeOffset + 4;

    /// <summary>The MapVote packet's own-vote field: a recording stores −1 (a replay viewer voted for nothing).</summary>
    public const int MapVoteOwnVoteOffset = MapVoteDeadlineOffset + 4 + 2;

    /// <summary>The waypoint body's sample time (first field), and the packet header a replay puts back in front.</summary>
    public const int WaypointsHeaderBytes = 1 + 4;

    /// <summary>Whether a channel's blocks are keyed per player (several live at once, each sticky on its own).</summary>
    public static bool IsKeyed(DemoStateChannel channel)
        => channel is DemoStateChannel.PlayerView or DemoStateChannel.PlayerModeHud;

    /// <summary>The key of a block: the recorded player id for a keyed channel, 0 for the others (one block each).</summary>
    public static int KeyOf(DemoStateChannel channel, ReadOnlySpan<byte> block)
        => IsKeyed(channel) && block.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(block) : 0;

    /// <summary>A keyed block that says "this key is gone" (the player left): the key alone.</summary>
    public static bool IsTombstone(DemoStateChannel channel, ReadOnlySpan<byte> block)
        => IsKeyed(channel) && block.Length == 2;

    /// <summary>The tombstone for <paramref name="netId"/>.</summary>
    public static byte[] Tombstone(int netId)
    {
        var b = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)netId);
        return b;
    }

    /// <summary>Exact-structure check for the channels in this file (false for any other channel).</summary>
    public static bool IsWellFormed(DemoStateChannel channel, ReadOnlySpan<byte> block)
    {
        switch (channel)
        {
            case DemoStateChannel.GametypeStatus:
            {
                var r = new BitReader(block);
                return GametypeStatusBlock.Deserialize(ref r) is not null && r.Remaining == 0;
            }
            case DemoStateChannel.ItemsTime:
                return WalkItemsTime(block, null, 0, 0.0);
            case DemoStateChannel.Waypoints:
                return WalkWaypoints(block);
            case DemoStateChannel.MapVote:
                return WalkMapVote(block);
            case DemoStateChannel.PlayerView:
                return IsTombstone(channel, block)
                    ? KeyOf(channel, block) != 0
                    : DemoPlayerView.TryRead(block, out _, out _);
            case DemoStateChannel.PlayerModeHud:
                return KeyOf(channel, block) != 0 && (IsTombstone(channel, block) || ReadModeHud(block) is not null);
            case DemoStateChannel.OnslaughtDestruction:
            {
                var r = new BitReader(block);
                return OnslaughtDestructionWire.TryRead(ref r, out _, out bool camera) && !camera;
            }
            default:
                return false;
        }
    }

    /// <summary>The panels in a <see cref="DemoStateChannel.PlayerModeHud"/> block, or null (malformed, or a tombstone).</summary>
    public static ModeHud? ReadModeHud(ReadOnlySpan<byte> block)
    {
        if (block.Length < 3)
            return null;
        var r = new BitReader(block[2..]);
        return ModeHud.Read(ref r) is { Kind: not ModeHudKind.None } hud ? hud : null;
    }

    // =====================================================================================
    //  Time rebase (recording clock → the replay world's clock)
    // =====================================================================================

    /// <summary>
    /// Move one recorded absolute time by <paramref name="offset"/>, keeping the sign conventions these stats use: 0
    /// stays 0 ("none"), a positive time moves forward, a negated time ("available now" / "respawning") stays negated
    /// with its magnitude moved. −1 (the item-time reset sentinel) is a flag, not a time, and is kept.
    /// </summary>
    public static float RebaseSigned(float recorded, double offset)
    {
        if (recorded == 0f || recorded == -1f || !float.IsFinite(recorded))
            return recorded;
        return recorded > 0f ? (float)(recorded + offset) : (float)(recorded - offset);
    }

    /// <summary>A copy of a recorded ItemsTime packet with every time rebased, or null when malformed.</summary>
    public static byte[]? RebaseItemsTime(ReadOnlySpan<byte> packet, double offset)
    {
        var w = new BitWriter(packet.Length);
        return TryWriteItemsTime(w, packet, offset) ? w.ToArray() : null;
    }

    /// <summary>[T78 recorder gaps] Append a recorded ItemsTime packet to <paramref name="into"/> with every time rebased
    /// (the replay host's reused writer: no copy per viewer). False, with <paramref name="into"/> unchanged in length,
    /// when malformed.</summary>
    public static bool TryWriteItemsTime(BitWriter into, ReadOnlySpan<byte> packet, double offset)
    {
        int start = into.Length;
        if (!WalkItemsTime(packet, null, 0, 0.0))
            return false;
        into.WriteBytes(packet);
        return WalkItemsTime(packet, into, start, offset);
    }

    /// <summary>[T78 recorder gaps] The ItemsTime packet that takes the panel down (tier 0, no table: what a live server
    /// with the mutator off sends). A replay sends it once to a viewer who was shown a recorded table when the playhead
    /// moves to before the first one, so the viewer does not keep timers from later in the match.</summary>
    public static void WriteClearedItemsTime(BitWriter into)
    {
        into.WriteByte(ControlItemsTime);
        into.WriteByte(0);
        into.WriteByte(0);
    }

    /// <summary>A Waypoints packet for the recorded body under this host's <paramref name="sequence"/>, its sample time
    /// rebased, or null when malformed.</summary>
    public static byte[]? EncodeWaypoints(ReadOnlySpan<byte> body, uint sequence, double offset)
    {
        if (!WalkWaypoints(body))
            return null;
        var w = new BitWriter(WaypointsHeaderBytes + body.Length);
        return TryWriteWaypoints(w, body, sequence, offset) ? w.ToArray() : null;
    }

    /// <summary>
    /// [T78 recorder gaps] Append the Waypoints packet for a recorded body to <paramref name="into"/>, under this host's
    /// <paramref name="sequence"/> and with its sample time rebased. The per-viewer, per-broadcast path: it does not walk
    /// the sprites again, because every block an <see cref="IReplayStateSource"/> hands out was checked whole when the
    /// playback took it (<c>DemoPlayback.ApplyState</c> → <see cref="IsWellFormed"/>); only the head is checked here.
    /// </summary>
    public static bool TryWriteWaypoints(BitWriter into, ReadOnlySpan<byte> body, uint sequence, double offset)
    {
        if (body.Length < 5)
            return false;
        float time = BinaryPrimitives.ReadSingleLittleEndian(body);
        if (!float.IsFinite(time))
            return false;
        into.WriteByte(ControlWaypoints);
        into.WriteLong(unchecked((int)sequence));
        into.WriteFloat((float)(time + offset));
        into.WriteBytes(body[4..]);
        return true;
    }

    /// <summary>Whether a recorded waypoint body lists no sprite (sent reliably once, like live).</summary>
    public static bool WaypointsEmpty(ReadOnlySpan<byte> body) => body.Length < 5 || body[4] == 0;

    /// <summary>
    /// [T78 recorder gaps] The sample time the recorder writes at the head of a Waypoints body. The client reads that
    /// time only to stamp a radar ping it has not seen before (<c>ClientNet.HandleWaypoints</c>), so it matters only
    /// while some sprite pings. The live sender writes the current time every tick; recording it that way would make
    /// every block differ from the last, defeating the sink's change dedup and writing a state frame per tick for
    /// sprites that never move (flags at base, Domination points) or for no sprites at all. Zero when nothing pings.
    /// </summary>
    public static float WaypointsRecordTime(float now, bool anyPinging) => anyPinging ? now : 0f;

    /// <summary>A copy of a recorded MapVote packet with its sample time and deadline rebased, or null when malformed.</summary>
    public static byte[]? RebaseMapVote(ReadOnlySpan<byte> packet, double offset)
    {
        if (!WalkMapVote(packet))
            return null;
        var w = new BitWriter(packet.Length);
        return TryWriteMapVote(w, packet, offset) ? w.ToArray() : null;
    }

    /// <summary>[T78 recorder gaps] Append a recorded MapVote packet to <paramref name="into"/> with its sample time and
    /// deadline rebased. Fixed offsets, no walk: the block was checked whole when the playback took it.</summary>
    public static bool TryWriteMapVote(BitWriter into, ReadOnlySpan<byte> packet, double offset)
    {
        if (packet.Length < MapVoteOwnVoteOffset + 2 || packet[0] != ControlMapVote)
            return false;
        int start = into.Length;
        into.WriteBytes(packet);
        float sample = BinaryPrimitives.ReadSingleLittleEndian(packet[MapVoteTimeOffset..]);
        into.PatchFloatAt(start + MapVoteTimeOffset, (float)(sample + offset));
        float d = BinaryPrimitives.ReadSingleLittleEndian(packet[MapVoteDeadlineOffset..]);
        if (d > 0f)
            into.PatchFloatAt(start + MapVoteDeadlineOffset, (float)(d + offset));
        return true;
    }

    /// <summary>A MapVote packet that hides the ballot: what a replay sends a viewer who saw one when the playhead moves
    /// to before the vote was recorded (no block then exists to send, and the panel must not stay up).</summary>
    public static byte[] HiddenMapVote()
    {
        var w = new BitWriter(24);
        WriteHiddenMapVote(w);
        return w.ToArray();
    }

    /// <summary>Append <see cref="HiddenMapVote"/>'s bytes to <paramref name="w"/>.</summary>
    public static void WriteHiddenMapVote(BitWriter w)
    {
        w.WriteByte(ControlMapVote);
        w.WriteBool(false);   // showing
        w.WriteBool(false);   // finished
        w.WriteBool(false);   // gametype vote
        w.WriteBool(false);   // detail
        w.WriteFloat(0f);     // sample time
        w.WriteFloat(-1f);    // no deadline
        w.WriteShort(0);      // winner
        w.WriteShort(-1);     // own vote
        w.WriteBool(false);   // abstain
        w.WriteByte(0);       // candidates
    }

    /// <summary>Whether a recorded MapVote packet hides the ballot (its "showing" flag is off).</summary>
    public static bool MapVoteHidden(ReadOnlySpan<byte> packet) => packet.Length < 2 || packet[1] == 0;

    // =====================================================================================
    //  Player-id remap of the mode status block (the replay id space, like the scoreboard)
    // =====================================================================================

    /// <summary>
    /// Rewrite every player net id in a <see cref="GametypeStatusBlock"/> through <paramref name="remap"/>, in place:
    /// the eliminated and hunter id lists, and the Keepaway / NexBall carrier. Returns false on a truncated or unknown
    /// block (ids before the cut are patched). An id of 0 ("nobody") is never remapped.
    /// </summary>
    public static bool RemapGametypeStatusIds(Span<byte> block, Func<int, int> remap)
    {
        var r = new BitReader(block);
        var kind = (GametypeStatusBlock.Kind)r.ReadByte();
        r.ReadByte(); // my team index
        r.ReadByte(); // team count
        switch (kind)
        {
            case GametypeStatusBlock.Kind.ClanArena:
            case GametypeStatusBlock.Kind.FreezeTag:
                r.ReadBytes(4);
                return RemapIdList(block, ref r, remap);
            case GametypeStatusBlock.Kind.Survival:
                r.ReadByte();
                return RemapIdList(block, ref r, remap) && RemapIdList(block, ref r, remap);
            case GametypeStatusBlock.Kind.Keepaway:
            case GametypeStatusBlock.Kind.NexBall:
                return RemapId(block, ref r, remap);
            case GametypeStatusBlock.Kind.KeyHunt:
            case GametypeStatusBlock.Kind.Ctf:
            case GametypeStatusBlock.Kind.Domination:
            case GametypeStatusBlock.Kind.TeamKeepaway:
            case GametypeStatusBlock.Kind.Lms:
                return !r.BadRead; // no player ids in these payloads
            default:
                return false;
        }
    }

    private static bool RemapIdList(Span<byte> block, ref BitReader r, Func<int, int> remap)
    {
        int n = r.ReadByte();
        for (int i = 0; i < n; i++)
            if (!RemapId(block, ref r, remap))
                return false;
        return !r.BadRead;
    }

    private static bool RemapId(Span<byte> block, ref BitReader r, Func<int, int> remap)
    {
        int at = r.Position;
        int id = r.ReadUShort();
        if (r.BadRead)
            return false;
        if (id != 0)
            BinaryPrimitives.WriteUInt16LittleEndian(block.Slice(at, 2), (ushort)remap(id));
        return true;
    }

    // =====================================================================================
    //  Structure walks
    // =====================================================================================

    /// <summary>Walk an ItemsTime packet; when <paramref name="rebaseInto"/> (holding a copy of the packet from byte
    /// <paramref name="at0"/>) is given, patch every time in it rebased by <paramref name="offset"/>.</summary>
    private static bool WalkItemsTime(ReadOnlySpan<byte> packet, BitWriter? rebaseInto, int at0, double offset)
    {
        var r = new BitReader(packet);
        if (packet.Length < 3 || r.ReadByte() != ControlItemsTime || r.ReadByte() > 2)
            return false;
        int n = r.ReadByte();
        for (int i = 0; i < n; i++)
        {
            r.ReadString();
            int at = r.Position;
            float t = r.ReadFloat();
            if (r.BadRead || !float.IsFinite(t))
                return false;
            rebaseInto?.PatchFloatAt(at0 + at, RebaseSigned(t, offset));
        }
        return !r.BadRead && r.Remaining == 0;
    }

    private static bool WalkWaypoints(ReadOnlySpan<byte> body)
    {
        var r = new BitReader(body);
        if (!float.IsFinite(r.ReadFloat()))
            return false;
        int n = r.ReadByte();
        for (int i = 0; i < n && !r.BadRead; i++)
        {
            r.ReadLong();                                   // id
            float x = r.ReadFloat(), y = r.ReadFloat(), z = r.ReadFloat();
            r.ReadByte();                                   // team
            r.ReadString();                                 // sprite
            if ((r.ReadByte() & 0x80) != 0)                 // radar icon + ping flag
                r.ReadLong();                               //   ping sequence
            r.ReadBytes(3);                                 // colour
            float health = r.ReadFloat(), fade = r.ReadFloat();
            r.ReadByte();                                   // helpme
            float maxDistance = r.ReadFloat();
            r.ReadBool();                                   // hideable
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(health)
                || !float.IsFinite(fade) || !float.IsFinite(maxDistance))
                return false;
        }
        return !r.BadRead && r.Remaining == 0;
    }

    private static bool WalkMapVote(ReadOnlySpan<byte> packet)
    {
        var r = new BitReader(packet);
        if (packet.Length < MapVoteOwnVoteOffset + 2 || r.ReadByte() != ControlMapVote)
            return false;
        r.ReadBytes(4);                                     // showing, finished, gametype vote, detail
        if (!float.IsFinite(r.ReadFloat()) || !float.IsFinite(r.ReadFloat()))
            return false;
        r.ReadShort();                                      // winner
        r.ReadShort();                                      // own vote
        r.ReadBool();                                       // abstain
        int n = r.ReadByte();
        for (int i = 0; i < n && !r.BadRead; i++)
        {
            r.ReadString();
            r.ReadShort();
            r.ReadBool();
            r.ReadString();
        }
        return !r.BadRead && r.Remaining == 0;
    }
}
