using System.Security.Cryptography;
using System.Text;

namespace Conductor.Protocol;

/// <summary>What a game signs to show that a player key belongs to the account it is signed in to
/// (protocol/player-accounts-v1.md §5).
///
/// The hash is SHA-512, and that is a security property rather than a taste. The game already signs
/// whatever bytes a game server sends it, with SHA-256, to join that server. Were linking to accept
/// SHA-256 too, a hostile server could pass a player this message as its join challenge and link the
/// player's key to an account of its own.</summary>
public static class AccountLink
{
    public static byte[] Message(string issuer, string accountId, string challenge) =>
        Encoding.UTF8.GetBytes($"vortex-account-link-v1\n{issuer}\n{accountId}\n{challenge}");

    public static byte[] Sign(ECDsa key, string issuer, string accountId, string challenge) =>
        key.SignData(Message(issuer, accountId, challenge), HashAlgorithmName.SHA512,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <summary>The key's fingerprint when the proof holds, else null. Never throws.</summary>
    public static string? Verify(byte[] publicKeySpki, byte[] signature, string issuer, string accountId,
        string challenge)
    {
        try
        {
            using var key = VortexArena.Net.P256.Create();
            key.ImportSubjectPublicKeyInfo(publicKeySpki, out _);
            // One key, one fingerprint: only the plain encoding of a P-256 key is taken.
            if (key.KeySize != 256 || !key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(publicKeySpki) ||
                key.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                return null;
            return key.VerifyData(Message(issuer, accountId, challenge), signature, HashAlgorithmName.SHA512,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
                ? Convert.ToHexString(SHA256.HashData(publicKeySpki)).ToLowerInvariant()
                : null;
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException or PlatformNotSupportedException)
        {
            return null;
        }
    }
}
