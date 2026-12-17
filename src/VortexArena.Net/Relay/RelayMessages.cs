using System.Text;

namespace VortexArena.Net.Relay;

// The uplink's message bodies [T80] (spec §18.3). Each Write emits the id byte and the body; each TryRead expects
// the reader positioned JUST AFTER the id byte (the caller dispatches on RelayCodec.PeekId) and returns false on
// anything malformed: truncated, trailing garbage, an oversized string, a wrong-length nonce or proof, a
// non-finite float. The relay faces the open internet, so a false here means "drop the link and log", never a
// half-filled message.

/// <summary>Server → relay, first packet.</summary>
public sealed record RelayHello(ushort Version, uint BuildParity, byte[] ServerNonce, string ServerName, string Map, string Gametype)
{
    public void Write(BitWriter w)
    {
        w.WriteByte((byte)RelayMessageId.Hello);
        w.WriteULong(RelayProtocol.Magic);
        w.WriteUShort(Version);
        w.WriteULong(BuildParity);
        w.WriteBytes(ServerNonce);
        RelayCodec.WriteBounded(w, ServerName, RelayProtocol.MaxNameBytes);
        RelayCodec.WriteBounded(w, Map, RelayProtocol.MaxNameBytes);
        RelayCodec.WriteBounded(w, Gametype, RelayProtocol.MaxNameBytes);
    }

    /// <summary>Read a Hello. <paramref name="wrongMagic"/> is set when the bytes were readable but not ours, so
    /// the relay can answer <see cref="RelayRejectCode.NotARelayClient"/> instead of a generic error.</summary>
    public static bool TryRead(ref BitReader r, out RelayHello? hello, out bool wrongMagic)
    {
        hello = null;
        wrongMagic = false;
        uint magic = r.ReadULong();
        if (r.BadRead) return false;
        if (magic != RelayProtocol.Magic) { wrongMagic = true; return false; }
        ushort version = (ushort)r.ReadUShort();
        uint parity = r.ReadULong();
        byte[] nonce = r.ReadBytes(RelayProtocol.NonceSize).ToArray();
        if (!RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxNameBytes, out string name)
            || !RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxNameBytes, out string map)
            || !RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxNameBytes, out string gametype))
            return false;
        if (r.BadRead || r.Remaining != 0 || nonce.Length != RelayProtocol.NonceSize) return false;
        hello = new RelayHello(version, parity, nonce, name, map, gametype);
        return true;
    }
}

/// <summary>Relay → server, answering a Hello whose magic matched.</summary>
public sealed record RelayChallenge(ushort Version, byte[] RelayNonce)
{
    public void Write(BitWriter w)
    {
        w.WriteByte((byte)RelayMessageId.Challenge);
        w.WriteUShort(Version);
        w.WriteBytes(RelayNonce);
    }

    public static bool TryRead(ref BitReader r, out RelayChallenge? challenge)
    {
        challenge = null;
        ushort version = (ushort)r.ReadUShort();
        byte[] nonce = r.ReadBytes(RelayProtocol.NonceSize).ToArray();
        if (r.BadRead || r.Remaining != 0 || nonce.Length != RelayProtocol.NonceSize) return false;
        challenge = new RelayChallenge(version, nonce);
        return true;
    }
}

/// <summary>Server → relay: the server's key proof (<see cref="RelayAuth.ServerProof"/>).</summary>
public sealed record RelayAuthProof(byte[] Proof)
{
    public void Write(BitWriter w)
    {
        w.WriteByte((byte)RelayMessageId.Auth);
        w.WriteBytes(Proof);
    }

    public static bool TryRead(ref BitReader r, out RelayAuthProof? auth)
    {
        auth = null;
        byte[] proof = r.ReadBytes(RelayProtocol.ProofSize).ToArray();
        if (r.BadRead || r.Remaining != 0 || proof.Length != RelayProtocol.ProofSize) return false;
        auth = new RelayAuthProof(proof);
        return true;
    }
}

/// <summary>Relay → server: accepted. <see cref="RelayProof"/> is <see cref="RelayAuth.RelayProof"/>.</summary>
public sealed record RelayAccept(uint StreamId, byte[] RelayProof)
{
    public void Write(BitWriter w)
    {
        w.WriteByte((byte)RelayMessageId.Accept);
        w.WriteULong(StreamId);
        w.WriteBytes(RelayProof);
    }

    public static bool TryRead(ref BitReader r, out RelayAccept? accept)
    {
        accept = null;
        uint streamId = r.ReadULong();
        byte[] proof = r.ReadBytes(RelayProtocol.ProofSize).ToArray();
        if (r.BadRead || r.Remaining != 0 || proof.Length != RelayProtocol.ProofSize) return false;
        accept = new RelayAccept(streamId, proof);
        return true;
    }
}

/// <summary>Relay → server: refused.</summary>
public sealed record RelayReject(RelayRejectCode Code, string Reason)
{
    public void Write(BitWriter w)
    {
        w.WriteByte((byte)RelayMessageId.Reject);
        w.WriteByte((byte)Code);
        RelayCodec.WriteBounded(w, Reason, RelayProtocol.MaxReasonBytes);
    }

    public static bool TryRead(ref BitReader r, out RelayReject? reject)
    {
        reject = null;
        var code = (RelayRejectCode)r.ReadByte();
        if (!RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxReasonBytes, out string reason)) return false;
        if (r.BadRead || r.Remaining != 0) return false;
        reject = new RelayReject(code, reason);
        return true;
    }
}

/// <summary>
/// Server → relay, right after Accept and again whenever <c>sv_relay_delay</c>, <c>sv_relay_delay_min</c> or
/// <c>sv_relay_chat</c> changes. <see cref="DelaySeconds"/> is already <see cref="RelayDelay.Effective"/>; the
/// relay re-checks <c>DelaySeconds &gt;= MinDelaySeconds</c> so a server bug cannot lower the floor, and it
/// never SHORTENS a running delay by jumping ahead (spec §18.4): it lets the buffer drain at normal speed
/// until the new delay is reached.
/// </summary>
public sealed record RelayStreamConfig(float DelaySeconds, float MinDelaySeconds, RelayChatPolicy Chat)
{
    public void Write(BitWriter w)
    {
        w.WriteByte((byte)RelayMessageId.StreamConfig);
        w.WriteFloat(DelaySeconds);
        w.WriteFloat(MinDelaySeconds);
        w.WriteByte((byte)Chat);
    }

    public static bool TryRead(ref BitReader r, out RelayStreamConfig? config)
    {
        config = null;
        float delay = r.ReadFloat();
        float min = r.ReadFloat();
        int chat = r.ReadByte();
        if (r.BadRead || r.Remaining != 0) return false;
        if (!IsValid(delay, min) || chat > (int)RelayChatPolicy.SpectatorsToPlayers) return false;
        config = new RelayStreamConfig(delay, min, (RelayChatPolicy)chat);
        return true;
    }

    /// <summary>Both finite, both within <c>[0, MaxDelaySeconds]</c>, and the delay not below the floor.</summary>
    public static bool IsValid(float delay, float min) =>
        float.IsFinite(delay) && float.IsFinite(min)
        && min >= 0f && delay >= min && delay <= RelayProtocol.MaxDelaySeconds;

    /// <summary>The config a server sends for its cvars: delay made effective, chat mapped from 0/1.</summary>
    public static RelayStreamConfig FromCvars(float delay, float delayMin, float chat)
    {
        float min = RelayDelay.Sanitize(delayMin);
        return new RelayStreamConfig(RelayDelay.Effective(delay, min), min,
            chat >= 1f ? RelayChatPolicy.SpectatorsToPlayers : RelayChatPolicy.RelayOnly);
    }
}

/// <summary>A chat line crossing the uplink, either way (<see cref="RelayMessageId.PlayerChat"/> or
/// <see cref="RelayMessageId.SpectatorChat"/>). The sender name is display text, never an identity: the
/// receiving end marks it as coming from the other side (spec §18.6).</summary>
public sealed record RelayChat(RelayMessageId Direction, string Sender, string Text)
{
    public void Write(BitWriter w)
    {
        if (Direction is not (RelayMessageId.PlayerChat or RelayMessageId.SpectatorChat))
            throw new InvalidOperationException($"RelayChat direction must be PlayerChat or SpectatorChat, not {Direction}.");
        w.WriteByte((byte)Direction);
        RelayCodec.WriteBounded(w, Sender, RelayProtocol.MaxNameBytes);
        RelayCodec.WriteBounded(w, Text, RelayProtocol.MaxChatBytes);
    }

    public static bool TryRead(ref BitReader r, RelayMessageId direction, out RelayChat? chat)
    {
        chat = null;
        if (direction is not (RelayMessageId.PlayerChat or RelayMessageId.SpectatorChat)) return false;
        if (!RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxNameBytes, out string sender)
            || !RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxChatBytes, out string text))
            return false;
        if (r.BadRead || r.Remaining != 0 || text.Length == 0) return false;
        chat = new RelayChat(direction, sender, text);
        return true;
    }
}

/// <summary>Either way: the link is closing.</summary>
public sealed record RelayBye(string Reason)
{
    public void Write(BitWriter w)
    {
        w.WriteByte((byte)RelayMessageId.Bye);
        RelayCodec.WriteBounded(w, Reason, RelayProtocol.MaxReasonBytes);
    }

    public static bool TryRead(ref BitReader r, out RelayBye? bye)
    {
        bye = null;
        if (!RelayCodec.TryReadBounded(ref r, RelayProtocol.MaxReasonBytes, out string reason)) return false;
        if (r.BadRead || r.Remaining != 0) return false;
        bye = new RelayBye(reason);
        return true;
    }
}

/// <summary>Small shared helpers for the uplink codecs.</summary>
public static class RelayCodec
{
    /// <summary>The id byte of an uplink datagram, or <see cref="RelayMessageId.None"/> for an empty one.</summary>
    public static RelayMessageId PeekId(ReadOnlySpan<byte> packet) =>
        packet.Length == 0 ? RelayMessageId.None : (RelayMessageId)packet[0];

    /// <summary>
    /// Write <paramref name="value"/> cut to at most <paramref name="maxBytes"/> of UTF-8, on a character boundary
    /// (never half a surrogate pair). Every writer goes through this so the sender can never produce what
    /// <see cref="TryReadBounded"/> refuses: a 300-byte hostname with colour codes would otherwise fail the
    /// Hello as malformed, and one long chat line would get the whole uplink dropped.
    /// </summary>
    public static void WriteBounded(BitWriter w, string? value, int maxBytes) => w.WriteString(Truncate(value, maxBytes));

    /// <summary>The longest prefix of <paramref name="value"/> whose UTF-8 form fits in <paramref name="maxBytes"/>.</summary>
    public static string Truncate(string? value, int maxBytes)
    {
        if (string.IsNullOrEmpty(value) || maxBytes <= 0) return "";
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;
        int bytes = 0, end = 0;
        while (end < value.Length)
        {
            int width = char.IsHighSurrogate(value[end]) && end + 1 < value.Length && char.IsLowSurrogate(value[end + 1]) ? 2 : 1;
            int size = Encoding.UTF8.GetByteCount(value.AsSpan(end, width));
            if (bytes + size > maxBytes) break;
            bytes += size;
            end += width;
        }
        return value[..end];
    }

    /// <summary>Read a length-prefixed string and refuse it when its UTF-8 form exceeds <paramref name="maxBytes"/>.</summary>
    public static bool TryReadBounded(ref BitReader r, int maxBytes, out string value)
    {
        value = r.ReadString();
        return !r.BadRead && Encoding.UTF8.GetByteCount(value) <= maxBytes;
    }
}
