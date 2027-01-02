using System;
using System.Buffers.Binary;

namespace VortexArena.Net.Demo;

/// <summary>
/// [T78] The decode layer over the recorded state channels (<see cref="DemoStateChannel"/>), the state-frame twin of
/// <see cref="DemoEventIndex"/>: recorded blocks are stored verbatim (spec §15 "packets are the source of truth"), and
/// the two things playback must change in them are patched in place rather than decoded and re-encoded —
/// recorded player ids in the scoreboard (the replay id space, like the snapshot) and the absolute game-start time in
/// the match clock (the replay world's clock, like the entity time fields DemoPlayback rebases).
/// </summary>
public static class DemoStateIndex
{
    /// <summary>Mirror of <c>NetControl.MatchState</c> / <c>NetControl.RadarLinks</c> (checked against the real
    /// enum when a replay opens, like <see cref="DemoEventIndex"/>'s mirrors).</summary>
    public const byte ControlMatchState = 18;
    public const byte ControlRadarLinks = 23;

    /// <summary>Byte offset of the game-start time in a MatchState packet (control byte, then the float) — the
    /// shared layout's (<see cref="MatchStateWire.GameStartPacketOffset"/>).</summary>
    public const int MatchStateGameStartOffset = MatchStateWire.GameStartPacketOffset;

    /// <summary>A RadarLinks packet's header: the control byte and the sender's 32-bit sequence. The demo records
    /// the graph without it (<see cref="RadarLinksBody"/>) and a replay re-heads it under its own sequence.</summary>
    public const int RadarLinksHeaderBytes = 1 + 4;

    /// <summary>One radar link on the wire: two (x, y, team) endpoints, floats and a byte each.</summary>
    private const int RadarLinkBytes = 2 * (4 + 4 + 1);

    /// <summary>Write a RadarLinks header (the live send and <see cref="EncodeRadarLinks"/> share it, so
    /// <see cref="RadarLinksHeaderBytes"/> is what both write).</summary>
    public static void WriteRadarLinksHeader(BitWriter w, byte control, uint sequence)
    {
        w.WriteByte(control);
        w.WriteLong(unchecked((int)sequence));
    }

    /// <summary>The graph of a RadarLinks packet without its header — what a recording stores. Empty when short.</summary>
    public static ReadOnlySpan<byte> RadarLinksBody(ReadOnlySpan<byte> packet)
        => packet.Length > RadarLinksHeaderBytes ? packet[RadarLinksHeaderBytes..] : ReadOnlySpan<byte>.Empty;

    /// <summary>
    /// Whether a recorded state block has exactly the structure its channel's reader expects, no more and no less.
    /// A demo is an untrusted file and these blocks go to every viewer: the score blocks are spliced into the middle
    /// of each snapshot (a block one byte long or short shifts every field after it — the entity section included),
    /// and the match clock and radar graph are sent as whole packets (a MatchState block that does not start with its
    /// own control byte would let a file send viewers any packet type, reliably). Playback drops a block that fails;
    /// the viewer keeps the previous one. Walks the layout without needing this build's score columns to match the
    /// recording's (the column count is in the block).
    /// </summary>
    public static bool IsWellFormed(DemoStateChannel channel, ReadOnlySpan<byte> block)
    {
        var r = new BitReader(block);
        switch (channel)
        {
            case DemoStateChannel.ScoreInfo:
                return ScoreInfoBlock.Deserialize(ref r) is not null && r.Remaining == 0;
            case DemoStateChannel.Scoreboard:
                return WalkScoreboard(ref r) && r.Remaining == 0;
            case DemoStateChannel.MatchState:
                if (block.Length == 0 || r.ReadByte() != ControlMatchState)
                    return false;
                return MatchStateWire.TryRead(ref r, out _) && r.Remaining == 0;
            case DemoStateChannel.RadarLinks:
                return block.Length >= 1 && block.Length == 1 + block[0] * RadarLinkBytes;
            case DemoStateChannel.GametypeStatus:
            case DemoStateChannel.ItemsTime:
            case DemoStateChannel.Waypoints:
            case DemoStateChannel.MapVote:
            case DemoStateChannel.PlayerView:
            case DemoStateChannel.PlayerModeHud:
            case DemoStateChannel.OnslaughtDestruction:
                return DemoLiveState.IsWellFormed(channel, block); // [T78 recorder gaps]
            default:
                return false;
        }
    }

    /// <summary>The scoreboard block's structure (<see cref="ScoreboardBlock.Serialize"/>), fields skipped.</summary>
    private static bool WalkScoreboard(ref BitReader r)
    {
        int columns = r.ReadByte();
        r.ReadULong();                       // layout hash
        if (columns > 64)
            return false;
        int rows = r.ReadByte();
        for (int i = 0; i < rows && !r.BadRead; i++)
        {
            r.ReadUShort(); r.ReadString(); r.ReadByte(); r.ReadBool(); r.ReadByte(); r.ReadByte(); r.ReadUShort(); r.ReadString();
            for (int c = 0; c < columns; c++)
                r.ReadInt24();
        }
        int teams = r.ReadByte();
        for (int i = 0; i < teams && !r.BadRead; i++)
        {
            r.ReadByte();
            r.ReadInt24();
        }
        int rankings = r.ReadByte();
        for (int i = 0; i < rankings && !r.BadRead; i++)
        {
            r.ReadInt24();
            r.ReadString();
        }
        r.ReadInt24(); r.ReadString(); r.ReadInt24(); r.ReadString(); // speed award
        int items = r.ReadByte();
        for (int i = 0; i < items && !r.BadRead; i++)
        {
            r.ReadString();
            r.ReadUShort();
        }
        return !r.BadRead;
    }

    /// <summary>
    /// Rewrite every row's player net id in a <see cref="ScoreboardBlock"/> payload through <paramref name="remap"/>,
    /// in place. Walks the layout without knowing the column meanings (the field count is in the block itself), so
    /// it works whatever the recording's score layout was. Returns false on a truncated block (rows before the cut
    /// are patched).
    /// </summary>
    public static bool RemapScoreboardIds(Span<byte> block, Func<int, int> remap)
    {
        var r = new BitReader(block);
        int columns = r.ReadByte();
        r.ReadULong();                       // layout hash
        int rows = r.ReadByte();
        for (int i = 0; i < rows; i++)
        {
            int idAt = r.Position;
            int id = r.ReadUShort();
            r.ReadString();                  // name
            r.ReadByte();                    // team
            r.ReadBool();                    // spectator
            r.ReadByte();                    // packet loss
            r.ReadByte();                    // handicap
            r.ReadUShort();                  // ping
            r.ReadString();                  // country
            for (int c = 0; c < columns; c++)
                r.ReadInt24();
            if (r.BadRead)
                return false;
            if (id != 0)
                BinaryPrimitives.WriteUInt16LittleEndian(block.Slice(idAt, 2), (ushort)remap(id));
        }
        return true;
    }

    /// <summary>A copy of a recorded MatchState packet with its game-start time moved by <paramref name="offset"/>
    /// seconds, or null when the bytes are not a MatchState packet at all (never pass anything else through as a
    /// "match clock"). Unlike optional event times, zero is a real start: no warmup or start delay.</summary>
    public static byte[]? RebaseMatchState(ReadOnlySpan<byte> packet, double offset)
    {
        if (packet.Length < MatchStateGameStartOffset + 4 || packet[0] != ControlMatchState)
            return null;
        byte[] copy = packet.ToArray();
        Span<byte> at = copy.AsSpan(MatchStateGameStartOffset, 4);
        float start = BinaryPrimitives.ReadSingleLittleEndian(at);
        if (float.IsFinite(start))
            BinaryPrimitives.WriteSingleLittleEndian(at, (float)(start + offset));
        return copy;
    }

    /// <summary>The game-start time a MatchState packet carries (NaN when malformed).</summary>
    public static float MatchStateGameStart(ReadOnlySpan<byte> packet)
        => packet.Length >= MatchStateGameStartOffset + 4 && packet[0] == ControlMatchState
            ? BinaryPrimitives.ReadSingleLittleEndian(packet.Slice(MatchStateGameStartOffset, 4))
            : float.NaN;

    /// <summary>A RadarLinks packet for the recorded graph <paramref name="body"/> under the sender's own
    /// <paramref name="sequence"/> (the viewer drops anything not newer than what it has).</summary>
    public static byte[] EncodeRadarLinks(ReadOnlySpan<byte> body, uint sequence)
    {
        var w = new BitWriter(RadarLinksHeaderBytes + body.Length);
        WriteRadarLinksHeader(w, ControlRadarLinks, sequence);
        w.WriteBytes(body);
        return w.ToArray();
    }

    /// <summary>Whether a recorded radar graph is the empty one (a count byte of 0) — sent reliably, like live.</summary>
    public static bool RadarLinksEmpty(ReadOnlySpan<byte> body) => body.IsEmpty || body[0] == 0;
}
