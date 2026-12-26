using System.Buffers.Binary;
using System.Net.Sockets;

namespace VortexArena.NeuralHost;

/// <summary>
/// The wire protocol between this host and the Python trainer.
///
/// <para>Every message is <c>[u8 opcode][u32 payload length][payload]</c>, little-endian throughout, which
/// is the byte order of every platform this ships on and of numpy's default.</para>
/// </summary>
public enum OpCode : byte
{
    /// <summary>Trainer to host: version, agents, ticks-per-step, stage, seed and the episode flags.</summary>
    Hello = 1,

    /// <summary>Host to trainer: observation size, action size, agent count.</summary>
    HelloAck = 2,

    /// <summary>Trainer to host: start a fresh episode. Payload empty.</summary>
    Reset = 3,

    /// <summary>Host to trainer: observations for every agent.</summary>
    Observation = 4,

    /// <summary>Trainer to host: one action per agent.</summary>
    Step = 5,

    /// <summary>Host to trainer: observations, rewards, done flags, truncation flags.</summary>
    StepResult = 6,

    /// <summary>Trainer to host: switch curriculum stage. Payload is one i32.</summary>
    SetStage = 7,

    /// <summary>Host to trainer: the finished episode's arrival stats.</summary>
    EpisodeStats = 8,

    /// <summary>Trainer to host: shut down.</summary>
    Close = 9,

    /// <summary>Host to trainer: something went wrong; payload is a UTF-8 message.</summary>
    Error = 10,
}

/// <summary>Length-prefixed framing over a <see cref="NetworkStream"/> using reusable flat send/receive buffers (O7).</summary>
public sealed class Frames
{
    /// <summary>
    /// Refuse a frame larger than this. A trainer bug that sends a garbage length would otherwise make the
    /// host try to allocate several gigabytes and die with an OOM that says nothing about the cause.
    /// </summary>
    public const int MaxFrame = 64 * 1024 * 1024;
    private const int HeaderSize = 5;
    // Place the 5-byte wire header at [3..8) so the payload starts at byte offset 8 (8-byte aligned for zero-copy float spans).
    private const int HeaderOffset = 3;
    private const int PayloadOffset = HeaderOffset + HeaderSize;

    private readonly Stream _stream;
    private readonly byte[] _readHeader = new byte[HeaderSize];
    private byte[] _readBuffer = new byte[64 * 1024];
    private byte[] _sendBuffer = new byte[64 * 1024];

    public Frames(Stream stream) => _stream = stream;

    /// <summary>
    /// Reserve <paramref name="payloadLen"/> bytes inside the flat reusable send buffer directly after the
    /// 5-byte frame header (at an 8-byte aligned offset) so callers can write payloads directly in place and
    /// flush with one syscall via <see cref="CommitSend"/>.
    /// </summary>
    public Span<byte> ReserveSendPayload(int payloadLen)
    {
        int total = PayloadOffset + payloadLen;
        if (_sendBuffer.Length < total)
            _sendBuffer = new byte[Math.Max(total, _sendBuffer.Length * 2)];
        return _sendBuffer.AsSpan(PayloadOffset, payloadLen);
    }

    /// <summary>Stamp the frame header and send header + payload in one single <see cref="Stream.Write"/> call.</summary>
    public void CommitSend(OpCode op, int payloadLen)
    {
        _sendBuffer[HeaderOffset] = (byte)op;
        BinaryPrimitives.WriteUInt32LittleEndian(_sendBuffer.AsSpan(HeaderOffset + 1, 4), (uint)payloadLen);
        _stream.Write(_sendBuffer, HeaderOffset, HeaderSize + payloadLen);
    }

    public void Write(OpCode op, ReadOnlySpan<byte> payload)
    {
        Span<byte> dst = ReserveSendPayload(payload.Length);
        payload.CopyTo(dst);
        CommitSend(op, payload.Length);
    }

    /// <summary>
    /// Read one frame. The returned span points into a reused buffer and is valid until the next read,
    /// which keeps the message loop from allocating a fresh array per step.
    /// </summary>
    public bool TryRead(out OpCode op, out ReadOnlySpan<byte> payload)
    {
        op = default;
        payload = default;
        if (!ReadExact(_readHeader, HeaderSize)) return false;

        op = (OpCode)_readHeader[0];
        int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(_readHeader.AsSpan(1));
        if (len < 0 || len > MaxFrame)
            throw new InvalidDataException($"frame length {len} is out of range");

        if (len > _readBuffer.Length) _readBuffer = new byte[Math.Max(len, _readBuffer.Length * 2)];
        if (len > 0 && !ReadExact(_readBuffer, len)) return false;

        payload = _readBuffer.AsSpan(0, len);
        return true;
    }

    private bool ReadExact(byte[] dest, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = _stream.Read(dest, read, count - read);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }
}
