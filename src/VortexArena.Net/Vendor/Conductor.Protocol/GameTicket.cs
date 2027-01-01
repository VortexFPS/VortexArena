using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Conductor.Protocol;

/// <summary>What a ticket says: this player, known to that one server, by this key, for a minute or two.
/// The format is protocol/player-accounts-v1.md §6.</summary>
public sealed record GameTicketClaims
{
    public required int Version { get; init; }

    /// <summary>The account service that signed it: its public address.</summary>
    public required string Issuer { get; init; }

    /// <summary>The server_id of the one server it is good for.</summary>
    public required string Server { get; init; }

    public required string AccountId { get; init; }
    public required string Name { get; init; }

    /// <summary>The player key the holder must also prove, by the ordinary session handshake. A ticket
    /// copied off the wire is worth nothing without that key.</summary>
    public required string KeyFingerprint { get; init; }

    public required long IssuedAt { get; init; }
    public required long ExpiresAt { get; init; }

    /// <summary>Unique per ticket, so a server can refuse one it has already taken.</summary>
    public required string TicketId { get; init; }
}

/// <summary>A public key tickets are signed with, as GET /api/v1/account/ticket-keys lists them.</summary>
public sealed record GameTicketKey(string KeyId, string PublicKey);

/// <summary>Signs and checks the tickets a player shows to a game server.
///
/// Three base64url parts joined by dots: the key id, the claims, and an ECDSA P-256 signature over the
/// first two exactly as they were sent. There is no algorithm field for a caller to choose.</summary>
public static class GameTicket
{
    public const int Version = 1;
    public const int MaxLength = 2048;
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    /// <summary>How far the two clocks may be apart.</summary>
    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);

    // Keeps a signature made here from ever being valid for anything else signed with the same key.
    private const string Context = "vortex-game-ticket-v1\n";

    public static string KeyIdOf(byte[] publicKeySpki) =>
        Convert.ToHexString(SHA256.HashData(publicKeySpki)).ToLowerInvariant()[..16];

    public static string Issue(GameTicketClaims claims, ECDsa key)
    {
        var body = Encode(Encoding.ASCII.GetBytes(KeyIdOf(key.ExportSubjectPublicKeyInfo()))) + "." +
                   Encode(JsonSerializer.SerializeToUtf8Bytes(claims, AnnounceProtocol.Json));
        return body + "." + Encode(key.SignData(Encoding.ASCII.GetBytes(Context + body),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    /// <summary>What a game server calls. Null unless every check passes; it never throws, because the
    /// input comes from an unknown player.</summary>
    /// <param name="serverId">This server's own server_id, from its announce response.</param>
    /// <param name="provenKeyFingerprint">The key this connection has already proven it holds.</param>
    public static GameTicketClaims? Verify(string? ticket, IEnumerable<GameTicketKey> keys, string issuer,
        string serverId, string provenKeyFingerprint, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(ticket) || ticket.Length > MaxLength)
            return null;
        var parts = ticket.Split('.');
        if (parts.Length != 3)
            return null;

        try
        {
            var keyId = Encoding.ASCII.GetString(Decode(parts[0]));
            var known = keys.FirstOrDefault(k => string.Equals(k.KeyId, keyId, StringComparison.Ordinal));
            if (known is null)
                return null;

            using var key = VortexArena.Net.P256.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(known.PublicKey), out _);
            if (!key.VerifyData(Encoding.ASCII.GetBytes(Context + parts[0] + "." + parts[1]), Decode(parts[2]),
                    HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                return null;

            var claims = JsonSerializer.Deserialize<GameTicketClaims>(Decode(parts[1]), AnnounceProtocol.Json);
            if (claims is not { Version: Version } ||
                !string.Equals(claims.Issuer, issuer, StringComparison.Ordinal) ||
                !string.Equals(claims.Server, serverId, StringComparison.Ordinal) ||
                !string.Equals(claims.KeyFingerprint, provenKeyFingerprint, StringComparison.Ordinal))
                return null;

            var skew = (long)ClockSkew.TotalSeconds;
            var at = now.ToUnixTimeSeconds();
            return at <= claims.ExpiresAt + skew && at >= claims.IssuedAt - skew &&
                   claims.ExpiresAt - claims.IssuedAt <= (long)Lifetime.TotalSeconds
                ? claims
                : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string Encode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Decode(string text) =>
        Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - text.Length % 4) % 4));
}

/// <summary>Remembers the tickets one server has taken, so each works once. Holds nothing past its expiry.</summary>
public sealed class GameTicketLog
{
    private readonly Dictionary<string, long> _taken = new(StringComparer.Ordinal);

    public bool TryTake(GameTicketClaims claims, DateTimeOffset now)
    {
        lock (_taken)
        {
            var at = now.ToUnixTimeSeconds() - (long)GameTicket.ClockSkew.TotalSeconds;
            foreach (var old in _taken.Where(t => t.Value < at).Select(t => t.Key).ToList())
                _taken.Remove(old);
            return _taken.TryAdd(claims.TicketId, claims.ExpiresAt);
        }
    }
}
