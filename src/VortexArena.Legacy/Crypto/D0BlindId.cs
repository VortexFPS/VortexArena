// Pure-C# d0_blind_id / div0 cryptographic engine using System.Numerics.BigInteger and
// System.Security.Cryptography (zero native dependencies).
// Implements Schnorr group arithmetic over a standard 1024-bit safe prime (RFC 2409 Group 2,
// matching Xonotic's Schnorr group order), key generation, CA signing/verification, DarkPlaces
// SHA-256 base64 fingerprints, and detached HTTP request signatures.
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace VortexArena.Legacy.Crypto;

/// <summary>DarkPlaces <c>crypto_getmyidstatus</c> / <c>crypto_getidstatus</c> status codes.</summary>
public enum D0KeyStatus
{
    /// <summary>No identity loaded or peer not authenticated (0).</summary>
    None = 0,
    /// <summary>Valid local keypair present, not signed by a trusted CA (1).</summary>
    Unsigned = 1,
    /// <summary>Valid keypair verified against the trusted authority public key (2).</summary>
    Signed = 2,
}

/// <summary>Schnorr multiplicative subgroup parameters <c>(p, g, q)</c> where <c>g^q ≡ 1 (mod p)</c>.</summary>
public sealed class D0SchnorrGroup
{
    public BigInteger Prime { get; }
    public BigInteger Generator { get; }
    public BigInteger Order { get; }

    public D0SchnorrGroup(BigInteger prime, BigInteger generator, BigInteger order)
    {
        if (!ValidateParameters(prime, generator, order))
            throw new ArgumentException("Invalid Schnorr group parameters.");
        Prime = prime;
        Generator = generator;
        Order = order;
    }

    public static bool TryCreate(BigInteger prime, BigInteger generator, BigInteger order, out D0SchnorrGroup? group)
    {
        group = null;
        if (!ValidateParameters(prime, generator, order))
            return false;
        group = new D0SchnorrGroup(prime, generator, order);
        return true;
    }

    public bool IsValidPublicElement(BigInteger value) =>
        value > BigInteger.One
        && value < Prime - BigInteger.One
        && BigInteger.ModPow(value, Order, Prime) == BigInteger.One;

    private static bool ValidateParameters(BigInteger p, BigInteger g, BigInteger q) =>
        p.GetBitLength() >= 128
        && !p.IsEven
        && q > BigInteger.One
        && q < p
        && g > BigInteger.One
        && g < p
        && BigInteger.ModPow(g, q, p) == BigInteger.One;

    public bool Matches(D0SchnorrGroup other) =>
        Prime == other.Prime && Generator == other.Generator && Order == other.Order;
}

/// <summary>A Schnorr signature pair <c>(Challenge, Response)</c>.</summary>
public sealed record D0SchnorrSignature(BigInteger Challenge, BigInteger Response);

/// <summary>
/// Trusted certificate authority public key (<c>key_0.d0pk</c>).
/// Holds group parameters <c>(p, g, q)</c> plus either a Schnorr CA public key <c>y = g^x mod p</c>
/// or an imported upstream RSA blind-signing authority <c>(n, e)</c>.
/// </summary>
public sealed class D0AuthorityPublicKey
{
    public D0SchnorrGroup Group { get; }
    public BigInteger GroupPrime => Group.Prime;
    public BigInteger Generator => Group.Generator;
    public BigInteger SubgroupOrder => Group.Order;

    /// <summary>Schnorr authority public key <c>y = g^x mod p</c> (zero for RSA-only imported authorities).</summary>
    public BigInteger AuthorityPublicKey { get; }

    /// <summary>True when loaded from an upstream RSA+Schnorr <c>.d0pk</c> buffer.</summary>
    public bool IsRsaAuthority { get; }
    public BigInteger RsaModulus { get; }
    public BigInteger RsaExponent { get; }

    /// <summary>Preserved canonical binary representation for exact SHA-256 fingerprinting.</summary>
    internal byte[]? RawCanonicalBytes { get; }

    /// <summary>44-character standard Base64 SHA-256 fingerprint (<c>crypto_keyfp</c>).</summary>
    public string Fingerprint { get; }

    public D0AuthorityPublicKey(
        BigInteger prime,
        BigInteger generator,
        BigInteger authorityPublicKey,
        BigInteger order,
        byte[]? canonicalBytes = null)
    {
        Group = new D0SchnorrGroup(prime, generator, order);
        if (!Group.IsValidPublicElement(authorityPublicKey))
            throw new ArgumentException("Authority public key is not in the Schnorr subgroup.", nameof(authorityPublicKey));
        AuthorityPublicKey = authorityPublicKey;
        IsRsaAuthority = false;
        RsaModulus = BigInteger.Zero;
        RsaExponent = BigInteger.Zero;
        RawCanonicalBytes = canonicalBytes?.ToArray();
        byte[] encoded = D0KeyFormat.WriteAuthorityPublicKey(this);
        RawCanonicalBytes = encoded;
        Fingerprint = D0KeyFormat.ComputeFingerprint64(encoded);
    }

    private D0AuthorityPublicKey(
        D0SchnorrGroup group,
        BigInteger rsaModulus,
        BigInteger rsaExponent,
        byte[] canonicalBytes)
    {
        Group = group;
        AuthorityPublicKey = BigInteger.Zero;
        IsRsaAuthority = true;
        RsaModulus = rsaModulus;
        RsaExponent = rsaExponent;
        RawCanonicalBytes = canonicalBytes.ToArray();
        Fingerprint = D0KeyFormat.ComputeFingerprint64(RawCanonicalBytes);
    }

    internal static D0AuthorityPublicKey CreateRsaAuthority(
        BigInteger prime,
        BigInteger generator,
        BigInteger order,
        BigInteger rsaModulus,
        BigInteger rsaExponent,
        byte[] canonicalBytes)
    {
        var group = new D0SchnorrGroup(prime, generator, order);
        return new D0AuthorityPublicKey(group, rsaModulus, rsaExponent, canonicalBytes);
    }

    public byte[] ToBytes() => D0KeyFormat.WriteAuthorityPublicKey(this);

    public override string ToString() => $"D0AuthorityPublicKey(keyfp={Fingerprint})";
}

/// <summary>
/// Certificate authority keypair used to sign player identities (primarily for local/test CAs).
/// Secret scalar is never exposed in <see cref="ToString"/>.
/// </summary>
public sealed class D0AuthorityKeyPair
{
    public D0AuthorityPublicKey PublicKey { get; }
    internal BigInteger PrivateExponent { get; }

    internal D0AuthorityKeyPair(D0AuthorityPublicKey publicKey, BigInteger privateExponent)
    {
        PublicKey = publicKey;
        PrivateExponent = privateExponent;
    }

    /// <summary>Signs a player's <see cref="D0Identity"/> and returns a signed copy with status <see cref="D0KeyStatus.Signed"/>.</summary>
    public D0Identity SignIdentity(D0Identity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return D0BlindId.SignIdentity(identity, this);
    }

    public override string ToString() => $"D0AuthorityKeyPair(keyfp={PublicKey.Fingerprint})";
}

/// <summary>
/// A player's local <c>d0_blind_id</c> identity (<c>key_0.d0sk</c> / <c>key_0.d0si</c>).
/// Secret material is never formatted by <see cref="ToString"/>.
/// </summary>
public sealed class D0Identity
{
    public D0SchnorrGroup Group { get; }
    public BigInteger PublicId { get; }
    internal BigInteger PrivateExponent { get; }
    public D0SchnorrSignature? CaSignature { get; }
    internal byte[]? CaRsaSignature { get; }

    /// <summary>44-character standard Base64 SHA-256 fingerprint (<c>crypto_idfp</c>).</summary>
    public string Fingerprint { get; }

    /// <summary>Key verification status: 1 (unsigned) or 2 (CA-signed).</summary>
    public D0KeyStatus Status { get; }

    internal D0Identity(
        D0SchnorrGroup group,
        BigInteger publicId,
        BigInteger privateExponent,
        D0SchnorrSignature? caSignature,
        byte[]? caRsaSignature,
        D0KeyStatus status)
    {
        Group = group;
        PublicId = publicId;
        PrivateExponent = privateExponent;
        CaSignature = caSignature;
        CaRsaSignature = caRsaSignature?.ToArray();
        Fingerprint = D0KeyFormat.ComputePublicIdFingerprint(publicId);
        Status = status;
    }

    /// <summary>Returns a copy whose <see cref="Status"/> has been re-evaluated against <paramref name="authorityKey"/>.</summary>
    public D0Identity VerifyAgainst(D0AuthorityPublicKey? authorityKey)
    {
        D0KeyStatus status = D0KeyFormat.ComputeIdentityStatus(Group, PublicId, CaSignature, CaRsaSignature, authorityKey);
        return status == Status
            ? this
            : new D0Identity(Group, PublicId, PrivateExponent, CaSignature, CaRsaSignature, status);
    }

    /// <summary>Serializes this identity to its binary <c>.d0sk</c> format. Treat returned bytes as secret!</summary>
    public byte[] ToSecretBytes() => D0KeyFormat.WriteIdentity(this);

    /// <summary>Serializes only the public ID <c>S</c>.</summary>
    public byte[] ToPublicIdBytes() => D0KeyFormat.WritePublicId(PublicId);

    public override string ToString() => $"D0Identity(idfp={Fingerprint}, status={Status})";
}

/// <summary>
/// Pure-C# <c>d0_blind_id</c> cryptographic operations: key generation, CA signing/verification,
/// Schnorr proofs, and detached message signatures for <c>X-D0-Blind-ID-Detached-Signature</c>.
/// </summary>
public static class D0BlindId
{
    /// <summary>HTTP header name used by DarkPlaces <c>crypto_uri_postbuf</c> and XonStat.</summary>
    public const string DetachedSignatureHeaderName = "X-D0-Blind-ID-Detached-Signature";

    private static ReadOnlySpan<byte> CaSignDomain => "d0_blind_id:ca-sign:v1"u8;
    private static ReadOnlySpan<byte> DetachedDomain => "d0_blind_id:detached:v1"u8;
    private static ReadOnlySpan<byte> HandshakeDomain => "d0_blind_id:handshake:v1"u8;

    /// <summary>
    /// Standard RFC 2409 Group 2 (1024-bit Oakley safe prime <c>p = 2q + 1</c>) with generator
    /// <c>g = 4</c> of exact prime order <c>q</c>, matching Xonotic's 1024-bit Schnorr group size.
    /// </summary>
    public static D0SchnorrGroup DefaultGroup { get; } = CreateDefaultGroup();

    private static D0SchnorrGroup CreateDefaultGroup()
    {
        // RFC 2409 Section 6.2 Second Oakley Group (1024-bit MODP safe prime).
        const string primeHex =
            "00" +
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD1" +
            "29024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
            "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245" +
            "E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE65381" +
            "FFFFFFFFFFFFFFFF";
        BigInteger p = BigInteger.Parse(primeHex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        BigInteger q = (p - BigInteger.One) >> 1;
        BigInteger g = new(4);
        return new D0SchnorrGroup(p, g, q);
    }

    /// <summary>Generates a cryptographically random scalar strictly in <c>[2, modulus - 1]</c>.</summary>
    public static BigInteger GenerateRandomScalar(BigInteger modulus)
    {
        if (modulus <= 3)
            throw new ArgumentOutOfRangeException(nameof(modulus), "Modulus must exceed 3.");

        BigInteger range = modulus - 2; // [0, modulus - 3], then add 2 -> [2, modulus - 1]
        int byteLen = (int)((range.GetBitLength() + 7) / 8);
        byte[] buf = new byte[byteLen];
        try
        {
            while (true)
            {
                RandomNumberGenerator.Fill(buf);
                // Mask extra high bits so rejection rate stays < 50%.
                int extraBits = byteLen * 8 - (int)range.GetBitLength();
                if (extraBits > 0)
                    buf[0] &= (byte)(0xFF >> extraBits);

                var candidate = new BigInteger(buf, isUnsigned: true, isBigEndian: true);
                if (candidate <= range)
                    return candidate + 2;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buf);
        }
    }

    /// <summary>Generates a new certificate authority keypair (<c>key_0.d0pk</c> + private signing key).</summary>
    public static D0AuthorityKeyPair GenerateAuthority(D0SchnorrGroup? group = null)
    {
        D0SchnorrGroup g = group ?? DefaultGroup;
        BigInteger x = GenerateRandomScalar(g.Order);
        BigInteger y = BigInteger.ModPow(g.Generator, x, g.Prime);
        var pub = new D0AuthorityPublicKey(g.Prime, g.Generator, y, g.Order);
        return new D0AuthorityKeyPair(pub, x);
    }

    /// <summary>Generates a new unsigned local player identity (<see cref="D0KeyStatus.Unsigned"/>).</summary>
    public static D0Identity GenerateIdentity(D0AuthorityPublicKey? authorityKey = null)
    {
        D0SchnorrGroup g = authorityKey?.Group ?? DefaultGroup;
        return GenerateIdentity(g);
    }

    /// <summary>Generates a new unsigned local player identity in <paramref name="group"/>.</summary>
    public static D0Identity GenerateIdentity(D0SchnorrGroup group)
    {
        ArgumentNullException.ThrowIfNull(group);
        BigInteger s = GenerateRandomScalar(group.Order);
        BigInteger pubId = BigInteger.ModPow(group.Generator, s, group.Prime);
        return new D0Identity(group, pubId, s, caSignature: null, caRsaSignature: null, D0KeyStatus.Unsigned);
    }

    /// <summary>Signs a player identity with a Schnorr CA keypair, returning a verified <see cref="D0KeyStatus.Signed"/> copy.</summary>
    public static D0Identity SignIdentity(D0Identity identity, D0AuthorityKeyPair authority)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(authority);
        if (!identity.Group.Matches(authority.PublicKey.Group))
            throw new ArgumentException("Identity group parameters do not match the authority key.");

        byte[] publicIdBytes = D0KeyFormat.WritePublicId(identity.PublicId);
        D0SchnorrSignature sig = SignSchnorr(
            authority.PublicKey.Group,
            authority.PrivateExponent,
            authority.PublicKey.AuthorityPublicKey,
            CaSignDomain,
            publicIdBytes);
        return new D0Identity(
            identity.Group,
            identity.PublicId,
            identity.PrivateExponent,
            sig,
            identity.CaRsaSignature,
            D0KeyStatus.Signed);
    }

    /// <summary>Verifies a Schnorr CA signature over a player's public ID against <paramref name="authorityKey"/>.</summary>
    public static bool VerifyIdentitySignature(
        BigInteger publicId,
        D0SchnorrSignature caSignature,
        D0AuthorityPublicKey authorityKey)
    {
        if (authorityKey is null || caSignature is null || authorityKey.IsRsaAuthority)
            return false;
        if (!authorityKey.Group.IsValidPublicElement(publicId))
            return false;
        byte[] publicIdBytes = D0KeyFormat.WritePublicId(publicId);
        return VerifySchnorr(
            authorityKey.Group,
            authorityKey.AuthorityPublicKey,
            CaSignDomain,
            publicIdBytes,
            caSignature);
    }

    /// <summary>
    /// Verifies an upstream RSA full-domain-hash signature over a player's public ID against an
    /// imported RSA <paramref name="authorityKey"/>.
    /// </summary>
    public static bool VerifyRsaIdentitySignature(
        BigInteger publicId,
        ReadOnlySpan<byte> rsaSignatureBytes,
        D0AuthorityPublicKey authorityKey)
    {
        if (authorityKey is null || !authorityKey.IsRsaAuthority || rsaSignatureBytes.IsEmpty)
            return false;
        if (!authorityKey.Group.IsValidPublicElement(publicId))
            return false;

        BigInteger sig = new(rsaSignatureBytes, isUnsigned: true, isBigEndian: true);
        if (sig <= BigInteger.One || sig >= authorityKey.RsaModulus)
            return false;

        BigInteger recovered = BigInteger.ModPow(sig, authorityKey.RsaExponent, authorityKey.RsaModulus);
        byte[] expectedDigest = SHA256.HashData(D0KeyFormat.WritePublicId(publicId));
        BigInteger expectedInt = new BigInteger(expectedDigest, isUnsigned: true, isBigEndian: true) % authorityKey.RsaModulus;
        return recovered == expectedInt;
    }

    // ---- detached signatures (X-D0-Blind-ID-Detached-Signature) --------------------------------

    /// <summary>
    /// Creates a Base64 detached signature over <paramref name="message"/> suitable for the
    /// <c>X-D0-Blind-ID-Detached-Signature</c> HTTP header used by DarkPlaces <c>crypto_uri_postbuf</c>.
    /// </summary>
    public static string SignDetached(D0Identity identity, ReadOnlySpan<byte> message)
    {
        ArgumentNullException.ThrowIfNull(identity);
        D0SchnorrSignature sig = SignSchnorr(
            identity.Group,
            identity.PrivateExponent,
            identity.PublicId,
            DetachedDomain,
            message);
        return D0KeyFormat.EncodeDetachedSignature(
            identity.PublicId,
            sig,
            identity.CaSignature,
            identity.CaRsaSignature);
    }

    /// <summary>
    /// Verifies a Base64 detached signature over <paramref name="message"/> and extracts the
    /// signer's 44-character <c>crypto_idfp</c> and <see cref="D0KeyStatus"/>.
    /// </summary>
    public static bool VerifyDetached(
        ReadOnlySpan<byte> message,
        string base64Signature,
        D0AuthorityPublicKey? authorityKey,
        out string signerIdFp,
        out D0KeyStatus signerStatus)
    {
        signerIdFp = "";
        signerStatus = D0KeyStatus.None;

        if (!D0KeyFormat.TryDecodeDetachedSignature(
                base64Signature,
                out BigInteger signerPubId,
                out D0SchnorrSignature? sig,
                out D0SchnorrSignature? caSig,
                out byte[]? caRsaSig)
            || sig is null)
            return false;

        D0SchnorrGroup group = authorityKey?.Group ?? DefaultGroup;
        if (!group.IsValidPublicElement(signerPubId))
            return false;
        if (!VerifySchnorr(group, signerPubId, DetachedDomain, message, sig))
            return false;

        signerIdFp = D0KeyFormat.ComputePublicIdFingerprint(signerPubId);
        signerStatus = D0KeyFormat.ComputeIdentityStatus(group, signerPubId, caSig, caRsaSig, authorityKey);
        return true;
    }

    // ---- handshake Schnorr proof helpers -------------------------------------------------------

    internal static D0SchnorrSignature SignHandshakeTranscript(D0Identity identity, ReadOnlySpan<byte> transcript)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return SignSchnorr(identity.Group, identity.PrivateExponent, identity.PublicId, HandshakeDomain, transcript);
    }

    internal static bool VerifyHandshakeTranscript(
        D0SchnorrGroup group,
        BigInteger peerPublicId,
        ReadOnlySpan<byte> transcript,
        D0SchnorrSignature proof)
    {
        if (!group.IsValidPublicElement(peerPublicId))
            return false;
        return VerifySchnorr(group, peerPublicId, HandshakeDomain, transcript, proof);
    }

    // ---- core Schnorr primitives ---------------------------------------------------------------

    private static D0SchnorrSignature SignSchnorr(
        D0SchnorrGroup group,
        BigInteger secretExponent,
        BigInteger publicKey,
        ReadOnlySpan<byte> domain,
        ReadOnlySpan<byte> message)
    {
        while (true)
        {
            BigInteger k = GenerateRandomScalar(group.Order);
            BigInteger r = BigInteger.ModPow(group.Generator, k, group.Prime);
            BigInteger c = ComputeChallenge(group.Order, domain, r, publicKey, message);
            if (c.IsZero)
                continue;

            // z = (k - c * x) mod q -> verification checks g^z * y^c == g^k == r (mod p).
            BigInteger z = (k - (c * secretExponent) % group.Order) % group.Order;
            if (z.Sign < 0)
                z += group.Order;
            return new D0SchnorrSignature(c, z);
        }
    }

    private static bool VerifySchnorr(
        D0SchnorrGroup group,
        BigInteger publicKey,
        ReadOnlySpan<byte> domain,
        ReadOnlySpan<byte> message,
        D0SchnorrSignature signature)
    {
        BigInteger c = signature.Challenge;
        BigInteger z = signature.Response;
        if (c <= BigInteger.Zero || c >= group.Order)
            return false;
        if (z < BigInteger.Zero || z >= group.Order)
            return false;
        if (!group.IsValidPublicElement(publicKey))
            return false;

        BigInteger rPrime = (BigInteger.ModPow(group.Generator, z, group.Prime)
                           * BigInteger.ModPow(publicKey, c, group.Prime)) % group.Prime;
        BigInteger cPrime = ComputeChallenge(group.Order, domain, rPrime, publicKey, message);

        byte[] cBytes = D0KeyFormat.EncodeUnsignedBigEndian(c);
        byte[] cPrimeBytes = D0KeyFormat.EncodeUnsignedBigEndian(cPrime);
        return CryptographicOperations.FixedTimeEquals(cBytes, cPrimeBytes);
    }

    private static BigInteger ComputeChallenge(
        BigInteger order,
        ReadOnlySpan<byte> domain,
        BigInteger commitment,
        BigInteger publicKey,
        ReadOnlySpan<byte> message)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendLengthPrefixed(hash, domain);
        AppendLengthPrefixed(hash, D0KeyFormat.EncodeUnsignedBigEndian(commitment));
        AppendLengthPrefixed(hash, D0KeyFormat.EncodeUnsignedBigEndian(publicKey));
        AppendLengthPrefixed(hash, message);
        byte[] digest = hash.GetHashAndReset();
        return new BigInteger(digest, isUnsigned: true, isBigEndian: true) % order;
    }

    private static void AppendLengthPrefixed(IncrementalHash hash, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        hash.AppendData(len);
        if (!data.IsEmpty)
            hash.AppendData(data);
    }

    /// <summary>Computes a SHA-256 hex digest (lowercase) for <c>digest_hex("SHA256", ...)</c>.</summary>
    public static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}
