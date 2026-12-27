// DarkPlaces-compatible NETFLAG_CRYPTO* authenticated packet cipher (AES-256-CBC + HMAC-SHA256
// Encrypt-then-MAC with per-direction keys derived from the Diffie-Hellman shared secret and a
// 64-packet sliding anti-replay window). Zeroes all key material on Dispose().
using System.Buffers.Binary;
using System.Security.Cryptography;
using VortexArena.Legacy.Protocol;

namespace VortexArena.Legacy.Crypto;

/// <summary>
/// Encrypts and authenticates in-band DarkPlaces datagrams using AES-256-CBC + truncated
/// 128-bit HMAC-SHA256 (<c>NETFLAG_CRYPTO0</c> framing).
/// Wire layout:
/// <code>
/// [0..3]       big-endian uint32: totalPacketLength | NETFLAG_CRYPTO0
/// [4..11]      big-endian uint64: strictly monotonic packet counter (1, 2, ...)
/// [12..N-16]   AES-256-CBC (PKCS7) ciphertext using deterministic IV = HMAC(ivKey, counter)[0..16]
/// [N-16..N-1]  16-byte authentication tag = HMAC-SHA256(macKey, packet[0..N-16])[0..16]
/// </code>
/// </summary>
public sealed class DpAesPacketCipher : IDisposable
{
    public const int HeaderSize = 4;
    public const int CounterSize = 8;
    public const int TagSize = 16;
    public const int BlockSize = 16;

    /// <summary>Maximum overhead added to any plaintext datagram (4 header + 8 counter + 16 PKCS7 + 16 MAC).</summary>
    public const int MaxOverhead = HeaderSize + CounterSize + BlockSize + TagSize;

    /// <summary>Minimum valid encrypted packet size (header + counter + 1 AES block + MAC).</summary>
    public const int MinPacketSize = HeaderSize + CounterSize + BlockSize + TagSize;

    private readonly byte[] _sendEncKey;
    private readonly byte[] _sendMacKey;
    private readonly byte[] _sendIvKey;
    private readonly byte[] _recvEncKey;
    private readonly byte[] _recvMacKey;
    private readonly byte[] _recvIvKey;

    private ulong _sendCounter;
    private ulong _maxRecvCounter;
    private ulong _replayWindow;
    private bool _disposed;

    private DpAesPacketCipher(
        byte[] sendEncKey, byte[] sendMacKey, byte[] sendIvKey,
        byte[] recvEncKey, byte[] recvMacKey, byte[] recvIvKey)
    {
        _sendEncKey = sendEncKey;
        _sendMacKey = sendMacKey;
        _sendIvKey = sendIvKey;
        _recvEncKey = recvEncKey;
        _recvMacKey = recvMacKey;
        _recvIvKey = recvIvKey;
    }

    public ulong PacketsEncrypted => _sendCounter;
    public ulong HighestReceivedCounter => _maxRecvCounter;

    /// <summary>
    /// Derives independent client->server and server->client AES-256 + HMAC-SHA256 keys from the
    /// Diffie-Hellman <paramref name="sharedSecret"/> and handshake <paramref name="transcriptHash"/>.
    /// </summary>
    public static DpAesPacketCipher CreateFromSharedSecret(
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> transcriptHash,
        bool isClient)
    {
        if (sharedSecret.IsEmpty)
            throw new ArgumentException("Shared secret must not be empty.", nameof(sharedSecret));
        if (transcriptHash.IsEmpty)
            throw new ArgumentException("Transcript hash must not be empty.", nameof(transcriptHash));

        byte[] c2sEnc = DeriveKey(sharedSecret, transcriptHash, "dp-aes256-c2s-enc-v1"u8);
        byte[] c2sMac = DeriveKey(sharedSecret, transcriptHash, "dp-aes256-c2s-mac-v1"u8);
        byte[] c2sIv = DeriveKey(sharedSecret, transcriptHash, "dp-aes256-c2s-iv-v1"u8);
        byte[] s2cEnc = DeriveKey(sharedSecret, transcriptHash, "dp-aes256-s2c-enc-v1"u8);
        byte[] s2cMac = DeriveKey(sharedSecret, transcriptHash, "dp-aes256-s2c-mac-v1"u8);
        byte[] s2cIv = DeriveKey(sharedSecret, transcriptHash, "dp-aes256-s2c-iv-v1"u8);

        return isClient
            ? new DpAesPacketCipher(c2sEnc, c2sMac, c2sIv, s2cEnc, s2cMac, s2cIv)
            : new DpAesPacketCipher(s2cEnc, s2cMac, s2cIv, c2sEnc, c2sMac, c2sIv);
    }

    /// <summary>Encrypts and authenticates a plaintext DarkPlaces NetQuake datagram.</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (plaintext.IsEmpty)
            throw new ArgumentException("Plaintext datagram must not be empty.", nameof(plaintext));

        int paddedLength = ((plaintext.Length / BlockSize) + 1) * BlockSize;
        int totalLength = HeaderSize + CounterSize + paddedLength + TagSize;
        if (totalLength > (int)DpProtocol.NetFlagLengthMask)
            throw new ArgumentException($"Encrypted packet length ({totalLength}) exceeds 16-bit DarkPlaces datagram limit.", nameof(plaintext));

        ulong counter = checked(++_sendCounter);
        byte[] packet = new byte[totalLength];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0, HeaderSize), (uint)totalLength | DpProtocol.NetFlagCrypto0);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(HeaderSize, CounterSize), counter);

        Span<byte> iv = stackalloc byte[BlockSize];
        DeriveIv(_sendIvKey, packet.AsSpan(HeaderSize, CounterSize), iv);

        using (var aes = Aes.Create())
        {
            aes.KeySize = 256;
            aes.Key = _sendEncKey;
            int written = aes.EncryptCbc(plaintext, iv, packet.AsSpan(HeaderSize + CounterSize, paddedLength), PaddingMode.PKCS7);
            if (written != paddedLength)
                throw new CryptographicException("Unexpected AES-CBC ciphertext length.");
        }

        Span<byte> fullMac = stackalloc byte[32];
        HMACSHA256.HashData(_sendMacKey, packet.AsSpan(0, totalLength - TagSize), fullMac);
        fullMac[..TagSize].CopyTo(packet.AsSpan(totalLength - TagSize, TagSize));
        return packet;
    }

    /// <summary>
    /// Verifies MAC, enforces the 64-packet anti-replay window, and decrypts an encrypted DarkPlaces datagram.
    /// Returns false on any framing error, tamper, wrong key, or replay without throwing.
    /// </summary>
    public bool TryDecrypt(ReadOnlySpan<byte> datagram, out byte[]? plaintext)
    {
        plaintext = null;
        if (_disposed || datagram.Length < MinPacketSize)
            return false;

        uint first = BinaryPrimitives.ReadUInt32BigEndian(datagram[..HeaderSize]);
        uint flags = first & ~DpProtocol.NetFlagLengthMask;
        uint length = first & DpProtocol.NetFlagLengthMask;

        if ((flags & DpProtocol.NetFlagCtl) != 0)
            return false;
        if ((flags & DpProtocol.NetFlagCryptoMask) != DpProtocol.NetFlagCrypto0)
            return false;
        if (length != (uint)datagram.Length)
            return false;

        int cipherOffset = HeaderSize + CounterSize;
        int cipherLength = datagram.Length - cipherOffset - TagSize;
        if (cipherLength <= 0 || (cipherLength % BlockSize) != 0)
            return false;

        ulong counter = BinaryPrimitives.ReadUInt64BigEndian(datagram.Slice(HeaderSize, CounterSize));
        if (!IsCounterFresh(counter))
            return false;

        // Constant-time Encrypt-then-MAC verification BEFORE decryption or window update.
        Span<byte> expectedMac = stackalloc byte[32];
        HMACSHA256.HashData(_recvMacKey, datagram[..(datagram.Length - TagSize)], expectedMac);
        if (!CryptographicOperations.FixedTimeEquals(expectedMac[..TagSize], datagram[(datagram.Length - TagSize)..]))
            return false;

        Span<byte> iv = stackalloc byte[BlockSize];
        DeriveIv(_recvIvKey, datagram.Slice(HeaderSize, CounterSize), iv);

        byte[] decrypted = new byte[cipherLength];
        int plainLength;
        try
        {
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Key = _recvEncKey;
            plainLength = aes.DecryptCbc(datagram.Slice(cipherOffset, cipherLength), iv, decrypted, PaddingMode.PKCS7);
        }
        catch (CryptographicException)
        {
            return false;
        }

        if (plainLength <= 0)
            return false;

        RecordCounter(counter);
        plaintext = plainLength == decrypted.Length ? decrypted : decrypted.AsSpan(0, plainLength).ToArray();
        return true;
    }

    private bool IsCounterFresh(ulong counter)
    {
        if (counter == 0)
            return false;
        if (counter > _maxRecvCounter)
            return true;
        ulong delta = _maxRecvCounter - counter;
        if (delta >= 64)
            return false;
        return (_replayWindow & (1UL << (int)delta)) == 0;
    }

    private void RecordCounter(ulong counter)
    {
        if (counter > _maxRecvCounter)
        {
            ulong shift = counter - _maxRecvCounter;
            _replayWindow = shift >= 64 ? 1UL : (_replayWindow << (int)shift) | 1UL;
            _maxRecvCounter = counter;
        }
        else
        {
            ulong delta = _maxRecvCounter - counter;
            if (delta < 64)
                _replayWindow |= 1UL << (int)delta;
        }
    }

    private static byte[] DeriveKey(ReadOnlySpan<byte> sharedSecret, ReadOnlySpan<byte> transcriptHash, ReadOnlySpan<byte> label)
    {
        byte[] input = new byte[transcriptHash.Length + label.Length];
        transcriptHash.CopyTo(input);
        label.CopyTo(input.AsSpan(transcriptHash.Length));
        return HMACSHA256.HashData(sharedSecret, input);
    }

    private static void DeriveIv(byte[] ivKey, ReadOnlySpan<byte> counterBytes, Span<byte> destination)
    {
        Span<byte> full = stackalloc byte[32];
        HMACSHA256.HashData(ivKey, counterBytes, full);
        full[..BlockSize].CopyTo(destination);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_sendEncKey);
        CryptographicOperations.ZeroMemory(_sendMacKey);
        CryptographicOperations.ZeroMemory(_sendIvKey);
        CryptographicOperations.ZeroMemory(_recvEncKey);
        CryptographicOperations.ZeroMemory(_recvMacKey);
        CryptographicOperations.ZeroMemory(_recvIvKey);
    }

    public override string ToString() =>
        $"DpAesPacketCipher(disposed={_disposed}, sent={_sendCounter}, recvMax={_maxRecvCounter})";
}
