// Pure-C# binary wire format for d0_blind_id keys, public IDs, and detached signatures.
// Follows divVerent/d0_blind_id's big-endian uint16 length-prefixed unsigned bignum framing,
// supporting both native Schnorr CA keys (p, g, y, q) and imported upstream Xonotic RSA+Schnorr
// key_0.d0pk / key_0.d0si buffers while preserving exact canonical bytes for SHA-256 fingerprints.
using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace VortexArena.Legacy.Crypto;

/// <summary>
/// Binary serialization and fingerprint helpers for <c>d0_blind_id</c> keys and identities.
/// Never includes secret values in exception messages.
/// </summary>
public static class D0KeyFormat
{
    /// <summary>Maximum encoded byte length of a single bignum (8192 bits).</summary>
    public const int MaxBigIntBytes = 1024;

    /// <summary>Maximum total key file size accepted from disk or the network (16 KiB).</summary>
    public const int MaxKeyBufferBytes = 16384;

    /// <summary>4-byte magic prefix for self-describing Vortex/d0_blind_id secret identity buffers.</summary>
    private static ReadOnlySpan<byte> IdentityMagic => "D0SK"u8;

    private const byte IdentityFormatVersion = 1;
    private const byte FlagHasCaSchnorrSig = 1 << 0;
    private const byte FlagHasCaRsaSig = 1 << 1;

    /// <summary>4-byte magic prefix for detached signature payloads.</summary>
    private static ReadOnlySpan<byte> DetachedMagic => "D0DS"u8;

    private const byte DetachedFormatVersion = 1;
    private const byte DetachedFlagHasCaSchnorrSig = 1 << 0;
    private const byte DetachedFlagHasCaRsaSig = 1 << 1;

    // ---- canonical big-endian unsigned integer framing -----------------------------------------

    /// <summary>
    /// Encodes a non-negative <see cref="BigInteger"/> into canonical minimal big-endian unsigned bytes
    /// (no leading zero padding; zero encodes as empty).
    /// </summary>
    public static byte[] EncodeUnsignedBigEndian(BigInteger value)
    {
        if (value.Sign < 0)
            throw new ArgumentOutOfRangeException(nameof(value), "d0_blind_id integers must be non-negative.");
        if (value.IsZero)
            return Array.Empty<byte>();
        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length > MaxBigIntBytes)
            throw new FormatException($"d0_blind_id integer exceeds maximum length ({MaxBigIntBytes} bytes).");
        return bytes;
    }

    /// <summary>Writes a uint16 big-endian length-prefixed unsigned <see cref="BigInteger"/>.</summary>
    public static void WriteBigInt(Stream stream, BigInteger value)
    {
        byte[] bytes = EncodeUnsignedBigEndian(value);
        Span<byte> lenBuf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lenBuf, (ushort)bytes.Length);
        stream.Write(lenBuf);
        if (bytes.Length > 0)
            stream.Write(bytes);
    }

    /// <summary>Writes raw length-prefixed bytes (uint16 big-endian length).</summary>
    public static void WriteBytes(Stream stream, ReadOnlySpan<byte> data)
    {
        if (data.Length > MaxBigIntBytes)
            throw new FormatException($"d0_blind_id field exceeds maximum length ({MaxBigIntBytes} bytes).");
        Span<byte> lenBuf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lenBuf, (ushort)data.Length);
        stream.Write(lenBuf);
        if (!data.IsEmpty)
            stream.Write(data);
    }

    /// <summary>Reads a uint16 big-endian length-prefixed unsigned <see cref="BigInteger"/>.</summary>
    public static bool TryReadBigInt(ReadOnlySpan<byte> data, ref int offset, out BigInteger value)
    {
        value = BigInteger.Zero;
        if (offset < 0 || offset + 2 > data.Length)
            return false;
        int len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
        offset += 2;
        if (len > MaxBigIntBytes || offset + len > data.Length)
            return false;
        value = len == 0
            ? BigInteger.Zero
            : new BigInteger(data.Slice(offset, len), isUnsigned: true, isBigEndian: true);
        offset += len;
        return true;
    }

    /// <summary>Reads uint16 big-endian length-prefixed bytes.</summary>
    public static bool TryReadBytes(ReadOnlySpan<byte> data, ref int offset, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (offset < 0 || offset + 2 > data.Length)
            return false;
        int len = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
        offset += 2;
        if (len > MaxBigIntBytes || offset + len > data.Length)
            return false;
        bytes = len == 0 ? Array.Empty<byte>() : data.Slice(offset, len).ToArray();
        offset += len;
        return true;
    }

    // ---- DarkPlaces-compatible SHA-256 base64 fingerprints -------------------------------------

    /// <summary>
    /// Computes the 44-character standard Base64 SHA-256 fingerprint of a canonical binary key or
    /// public ID buffer (matching DarkPlaces <c>d0_blind_id_fingerprint64_public_key</c> and
    /// <c>d0_blind_id_fingerprint64_public_id</c>).
    /// </summary>
    public static string ComputeFingerprint64(ReadOnlySpan<byte> canonicalBuffer)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(canonicalBuffer, digest);
        return Convert.ToBase64String(digest);
    }

    /// <summary>Computes the 44-char <c>crypto_idfp</c> for a player public ID <paramref name="publicId"/>.</summary>
    public static string ComputePublicIdFingerprint(BigInteger publicId)
    {
        byte[] canonical = WritePublicId(publicId);
        return ComputeFingerprint64(canonical);
    }

    /// <summary>Serializes a player public ID <c>S</c> to its canonical binary representation.</summary>
    public static byte[] WritePublicId(BigInteger publicId)
    {
        if (publicId <= BigInteger.One)
            throw new ArgumentOutOfRangeException(nameof(publicId), "Public ID must be greater than 1.");
        return EncodeUnsignedBigEndian(publicId);
    }

    // ---- authority public key (key_0.d0pk) -----------------------------------------------------

    /// <summary>
    /// Serializes an authority public key (<c>key_0.d0pk</c>) to canonical binary format:
    /// 4 big-endian length-prefixed bignums. Preserves raw upstream bytes if imported verbatim.
    /// </summary>
    public static byte[] WriteAuthorityPublicKey(D0AuthorityPublicKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.RawCanonicalBytes is { Length: > 0 } raw)
            return raw.ToArray();

        using var ms = new MemoryStream(512);
        if (key.IsRsaAuthority)
        {
            WriteBigInt(ms, key.RsaModulus);
            WriteBigInt(ms, key.RsaExponent);
            WriteBigInt(ms, key.GroupPrime);
            WriteBigInt(ms, key.Generator);
        }
        else
        {
            WriteBigInt(ms, key.GroupPrime);
            WriteBigInt(ms, key.Generator);
            WriteBigInt(ms, key.AuthorityPublicKey);
            WriteBigInt(ms, key.SubgroupOrder);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Parses a <c>d0_blind_id</c> authority public key (<c>key_0.d0pk</c>).
    /// Accepts both native Schnorr CA keys <c>(p, g, y, q)</c> and upstream Xonotic RSA+Schnorr
    /// authority public keys <c>(rsa_n, rsa_e, schnorr_G, schnorr_g)</c>.
    /// </summary>
    public static bool TryReadAuthorityPublicKey(ReadOnlySpan<byte> data, out D0AuthorityPublicKey? key)
    {
        key = null;
        if (data.IsEmpty || data.Length > MaxKeyBufferBytes)
            return false;

        int offset = 0;
        if (!TryReadBigInt(data, ref offset, out BigInteger v1)
            || !TryReadBigInt(data, ref offset, out BigInteger v2)
            || !TryReadBigInt(data, ref offset, out BigInteger v3)
            || !TryReadBigInt(data, ref offset, out BigInteger v4))
            return false;

        if (offset != data.Length)
            return false;

        if (v1 <= BigInteger.One || v2 <= BigInteger.One || v3 <= BigInteger.One || v4 <= BigInteger.One)
            return false;

        byte[] canonical = data.ToArray();

        // Distinguish upstream RSA+Schnorr (rsa_n large, rsa_e small odd, schnorr_G large, schnorr_g small)
        // from Schnorr CA (p large, g small, y large, q large).
        bool looksUpstreamRsa = v2.GetBitLength() <= 64 && v4.GetBitLength() <= 64 && !v2.IsEven && v1.GetBitLength() >= 256 && v3.GetBitLength() >= 128;
        if (looksUpstreamRsa)
        {
            BigInteger p = v3;
            BigInteger g = v4;
            BigInteger q = (p - BigInteger.One) >> 1;
            if (!D0SchnorrGroup.TryCreate(p, g, q, out _))
                return false;
            key = D0AuthorityPublicKey.CreateRsaAuthority(p, g, q, v1, v2, canonical);
            return true;
        }

        // Native Schnorr CA format: (p, g, y, q).
        if (v2 >= v1 || v3 >= v1 || v4 >= v1)
            return false;
        if (BigInteger.ModPow(v2, v4, v1) != BigInteger.One)
            return false;
        if (BigInteger.ModPow(v3, v4, v1) != BigInteger.One)
            return false;

        key = new D0AuthorityPublicKey(v1, v2, v3, v4, canonical);
        return true;
    }

    // ---- player secret identity (key_0.d0sk / key_0.d0si) --------------------------------------

    /// <summary>Serializes a player identity (<c>key_0.d0sk</c>) into binary format.</summary>
    public static byte[] WriteIdentity(D0Identity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        using var ms = new MemoryStream(768);
        ms.Write(IdentityMagic);
        ms.WriteByte(IdentityFormatVersion);

        byte flags = 0;
        if (identity.CaSignature is not null)
            flags |= FlagHasCaSchnorrSig;
        if (identity.CaRsaSignature is { Length: > 0 })
            flags |= FlagHasCaRsaSig;
        ms.WriteByte(flags);

        WriteBigInt(ms, identity.Group.Prime);
        WriteBigInt(ms, identity.Group.Generator);
        WriteBigInt(ms, identity.Group.Order);
        WriteBigInt(ms, identity.PublicId);
        WriteBigInt(ms, identity.PrivateExponent);

        if (identity.CaSignature is { } sig)
        {
            WriteBigInt(ms, sig.Challenge);
            WriteBigInt(ms, sig.Response);
        }
        if (identity.CaRsaSignature is { Length: > 0 } rsaSig)
            WriteBytes(ms, rsaSig);

        return ms.ToArray();
    }

    /// <summary>
    /// Parses a player identity buffer (<c>key_0.d0sk</c> or upstream <c>key_0.d0si</c>).
    /// When parsing an upstream <c>.d0si</c> that omits group parameters, <paramref name="authorityKey"/>
    /// supplies the group <c>(p, g, q)</c> (falling back to <see cref="D0BlindId.DefaultGroup"/>).
    /// </summary>
    public static bool TryReadIdentity(ReadOnlySpan<byte> data, D0AuthorityPublicKey? authorityKey, out D0Identity? identity)
    {
        identity = null;
        if (data.IsEmpty || data.Length > MaxKeyBufferBytes)
            return false;

        if (data.Length >= 6 && data[..4].SequenceEqual(IdentityMagic))
            return TryReadStructuredIdentity(data, authorityKey, out identity);

        return TryReadLegacyD0SiIdentity(data, authorityKey, out identity);
    }

    private static bool TryReadStructuredIdentity(ReadOnlySpan<byte> data, D0AuthorityPublicKey? authorityKey, out D0Identity? identity)
    {
        identity = null;
        if (data[4] != IdentityFormatVersion)
            return false;

        byte flags = data[5];
        int offset = 6;
        if (!TryReadBigInt(data, ref offset, out BigInteger p)
            || !TryReadBigInt(data, ref offset, out BigInteger g)
            || !TryReadBigInt(data, ref offset, out BigInteger q)
            || !TryReadBigInt(data, ref offset, out BigInteger pubId)
            || !TryReadBigInt(data, ref offset, out BigInteger privExp))
            return false;

        D0SchnorrSignature? caSig = null;
        if ((flags & FlagHasCaSchnorrSig) != 0)
        {
            if (!TryReadBigInt(data, ref offset, out BigInteger sigC)
                || !TryReadBigInt(data, ref offset, out BigInteger sigZ))
                return false;
            caSig = new D0SchnorrSignature(sigC, sigZ);
        }

        byte[]? rsaSig = null;
        if ((flags & FlagHasCaRsaSig) != 0)
        {
            if (!TryReadBytes(data, ref offset, out rsaSig))
                return false;
        }

        if (offset != data.Length)
            return false;

        if (!D0SchnorrGroup.TryCreate(p, g, q, out D0SchnorrGroup? group) || group is null)
            return false;
        if (privExp <= BigInteger.One || privExp >= group.Order)
            return false;
        if (BigInteger.ModPow(group.Generator, privExp, group.Prime) != pubId)
            return false;

        D0KeyStatus status = ComputeIdentityStatus(group, pubId, caSig, rsaSig, authorityKey);
        identity = new D0Identity(group, pubId, privExp, caSig, rsaSig, status);
        return true;
    }

    // Upstream d0_blind_id .d0si buffer: [len][schnorr_s] optionally followed by [len][schnorr_S_signature]
    // (or [len][schnorr_s][len][schnorr_S] / [len][schnorr_S][len][schnorr_s]).
    private static bool TryReadLegacyD0SiIdentity(ReadOnlySpan<byte> data, D0AuthorityPublicKey? authorityKey, out D0Identity? identity)
    {
        identity = null;
        D0SchnorrGroup group = authorityKey?.Group ?? D0BlindId.DefaultGroup;

        int offset = 0;
        if (!TryReadBigInt(data, ref offset, out BigInteger first))
            return false;

        BigInteger privExp;
        BigInteger pubId;
        byte[]? rsaSig = null;
        D0SchnorrSignature? caSig = null;

        if (offset == data.Length)
        {
            if (first <= BigInteger.One || first >= group.Order)
                return false;
            privExp = first;
            pubId = BigInteger.ModPow(group.Generator, privExp, group.Prime);
        }
        else
        {
            if (!TryReadBigInt(data, ref offset, out BigInteger second))
                return false;

            if (offset == data.Length)
            {
                // Support [priv, pub], [pub, priv], or [priv, rsaSig].
                if (first > BigInteger.One && first < group.Order && BigInteger.ModPow(group.Generator, first, group.Prime) == second)
                {
                    privExp = first;
                    pubId = second;
                }
                else if (second > BigInteger.One && second < group.Order && BigInteger.ModPow(group.Generator, second, group.Prime) == first)
                {
                    privExp = second;
                    pubId = first;
                }
                else if (first > BigInteger.One && first < group.Order && second > BigInteger.One)
                {
                    privExp = first;
                    pubId = BigInteger.ModPow(group.Generator, privExp, group.Prime);
                    rsaSig = EncodeUnsignedBigEndian(second);
                }
                else
                {
                    return false;
                }
            }
            else
            {
                if (first <= BigInteger.One || first >= group.Order)
                    return false;
                privExp = first;
                pubId = BigInteger.ModPow(group.Generator, privExp, group.Prime);

                if (!TryReadBigInt(data, ref offset, out BigInteger third))
                    return false;
                if (offset == data.Length)
                {
                    if (second == pubId && third > BigInteger.One)
                        rsaSig = EncodeUnsignedBigEndian(third);
                    else if (second > BigInteger.Zero && third >= BigInteger.Zero)
                        caSig = new D0SchnorrSignature(second, third);
                }
                else
                {
                    return false;
                }
            }
        }

        D0KeyStatus status = ComputeIdentityStatus(group, pubId, caSig, rsaSig, authorityKey);
        identity = new D0Identity(group, pubId, privExp, caSig, rsaSig, status);
        return true;
    }

    internal static D0KeyStatus ComputeIdentityStatus(
        D0SchnorrGroup group,
        BigInteger publicId,
        D0SchnorrSignature? caSig,
        byte[]? rsaSig,
        D0AuthorityPublicKey? authorityKey)
    {
        if (authorityKey is null)
            return D0KeyStatus.Unsigned;
        if (caSig is not null && D0BlindId.VerifyIdentitySignature(publicId, caSig, authorityKey))
            return D0KeyStatus.Signed;
        if (rsaSig is { Length: > 0 } && D0BlindId.VerifyRsaIdentitySignature(publicId, rsaSig, authorityKey))
            return D0KeyStatus.Signed;
        return D0KeyStatus.Unsigned;
    }

    // ---- detached signature header payload -----------------------------------------------------

    /// <summary>Encodes a detached signature into its Base64 header string.</summary>
    public static string EncodeDetachedSignature(
        BigInteger signerPublicId,
        D0SchnorrSignature signature,
        D0SchnorrSignature? caSignature = null,
        byte[]? caRsaSignature = null)
    {
        using var ms = new MemoryStream(512);
        ms.Write(DetachedMagic);
        ms.WriteByte(DetachedFormatVersion);

        byte flags = 0;
        if (caSignature is not null)
            flags |= DetachedFlagHasCaSchnorrSig;
        if (caRsaSignature is { Length: > 0 })
            flags |= DetachedFlagHasCaRsaSig;
        ms.WriteByte(flags);

        WriteBigInt(ms, signerPublicId);
        WriteBigInt(ms, signature.Challenge);
        WriteBigInt(ms, signature.Response);

        if (caSignature is { } ca)
        {
            WriteBigInt(ms, ca.Challenge);
            WriteBigInt(ms, ca.Response);
        }
        if (caRsaSignature is { Length: > 0 } rsa)
            WriteBytes(ms, rsa);

        return Convert.ToBase64String(ms.ToArray());
    }

    /// <summary>Decodes a Base64 detached signature string.</summary>
    public static bool TryDecodeDetachedSignature(
        string base64Signature,
        out BigInteger signerPublicId,
        out D0SchnorrSignature? signature,
        out D0SchnorrSignature? caSignature,
        out byte[]? caRsaSignature)
    {
        signerPublicId = BigInteger.Zero;
        signature = null;
        caSignature = null;
        caRsaSignature = null;

        if (string.IsNullOrWhiteSpace(base64Signature) || base64Signature.Length > MaxKeyBufferBytes * 2)
            return false;

        byte[] raw;
        try { raw = Convert.FromBase64String(base64Signature.Trim()); }
        catch (FormatException) { return false; }

        if (raw.Length < 6 || !raw.AsSpan(0, 4).SequenceEqual(DetachedMagic) || raw[4] != DetachedFormatVersion)
            return false;

        byte flags = raw[5];
        int offset = 6;
        if (!TryReadBigInt(raw, ref offset, out signerPublicId)
            || !TryReadBigInt(raw, ref offset, out BigInteger sigC)
            || !TryReadBigInt(raw, ref offset, out BigInteger sigZ))
            return false;

        signature = new D0SchnorrSignature(sigC, sigZ);

        if ((flags & DetachedFlagHasCaSchnorrSig) != 0)
        {
            if (!TryReadBigInt(raw, ref offset, out BigInteger caC)
                || !TryReadBigInt(raw, ref offset, out BigInteger caZ))
                return false;
            caSignature = new D0SchnorrSignature(caC, caZ);
        }
        if ((flags & DetachedFlagHasCaRsaSig) != 0)
        {
            if (!TryReadBytes(raw, ref offset, out caRsaSignature))
                return false;
        }

        return offset == raw.Length && signerPublicId > BigInteger.One;
    }
}
