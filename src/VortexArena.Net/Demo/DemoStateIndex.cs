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

    /// <summary>Byte offset of the game-start time in a MatchState packet (control byte, then the float).
    /// <c>ServerNet.SendMatchState</c> writes it first; keep it first.</summary>
    public const int MatchStateGameStartOffset = 1;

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
    /// seconds. A zero game start ("not started") stays zero, the same rule as every other rebased time.</summary>
    public static byte[] RebaseMatchState(ReadOnlySpan<byte> packet, double offset)
    {
        byte[] copy = packet.ToArray();
        if (copy.Length < MatchStateGameStartOffset + 4 || copy[0] != ControlMatchState)
            return copy;
        Span<byte> at = copy.AsSpan(MatchStateGameStartOffset, 4);
        float start = BinaryPrimitives.ReadSingleLittleEndian(at);
        if (start != 0f && float.IsFinite(start))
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
        var w = new BitWriter(8 + body.Length);
        w.WriteByte(ControlRadarLinks);
        w.WriteLong(unchecked((int)sequence));
        w.WriteBytes(body);
        return w.ToArray();
    }

    /// <summary>Whether a recorded radar graph is the empty one (a count byte of 0) — sent reliably, like live.</summary>
    public static bool RadarLinksEmpty(ReadOnlySpan<byte> body) => body.IsEmpty || body[0] == 0;
}
