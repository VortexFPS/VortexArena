// Persistent user-private storage for d0_blind_id keys (key_0.d0pk, key_0.d0sk / key_0.d0si)
// and cached peer host-key / encryption status for DarkPlaces crypto builtins and Wave 3 UI.
// Private key material is written atomically with owner-only permissions and is NEVER logged.
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace VortexArena.Legacy.Crypto;

/// <summary>Cached or live cryptographic metadata observed for a remote DarkPlaces server.</summary>
public readonly record struct PeerCryptoInfo(
    string KeyFp,
    string IdFp,
    int IdStatus,
    int EncryptLevel,
    bool Authenticated)
{
    /// <summary>DarkPlaces <c>crypto_getencryptlevel</c> formatted string (<c>"0"</c> or <c>"N AES256"</c>).</summary>
    public string EncryptLevelString =>
        EncryptLevel <= 0 ? "0" : string.Create(CultureInfo.InvariantCulture, $"{EncryptLevel} AES256");
}

/// <summary>Read-only public view of one local identity slot (0..15). Exposes no private material.</summary>
public readonly record struct D0IdentitySlotInfo(
    int Slot,
    bool HasAuthorityKey,
    string AuthorityKeyFp,
    bool HasIdentity,
    string IdentityFp,
    D0KeyStatus Status);

/// <summary>
/// Manages local <c>d0_blind_id</c> identity slots (0..15) in user-private storage with atomic writes,
/// plus a normalized peer host-key cache for <c>crypto_get*</c> builtins and XonStat authentication.
/// Thread-safe for concurrent reads from UI/HTTP tasks and the legacy session thread.
/// </summary>
public sealed class LegacyIdentityStore
{
    /// <summary>DarkPlaces <c>MAX_PUBKEYS</c> (crypto.h): 16 key slots (0..15).</summary>
    public const int MaxSlots = 16;

    private readonly object _lock = new();
    private readonly D0AuthorityPublicKey?[] _authorities = new D0AuthorityPublicKey?[MaxSlots];
    private readonly D0Identity?[] _identities = new D0Identity?[MaxSlots];
    private readonly ConcurrentDictionary<string, PeerCryptoInfo> _peers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Directory where <c>key_N.d0pk</c> and <c>key_N.d0sk</c> files live, or null for an in-memory store.
    /// </summary>
    public string? RootDirectory { get; }

    /// <summary>Optional safe diagnostic sink (never receives secret material).</summary>
    public Action<string>? Log { get; set; }

    public LegacyIdentityStore(string? rootDirectory = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory) ? null : Path.GetFullPath(rootDirectory);
    }

    // ---- slot inspection (public metadata only) ------------------------------------------------

    /// <summary>Returns public metadata for slot <paramref name="slot"/> (0..15).</summary>
    public D0IdentitySlotInfo GetSlotInfo(int slot)
    {
        if (!IsValidSlot(slot))
            throw new ArgumentOutOfRangeException(nameof(slot), $"Key slot must be between 0 and {MaxSlots - 1}.");

        lock (_lock)
        {
            D0AuthorityPublicKey? auth = _authorities[slot];
            D0Identity? id = _identities[slot];
            return new D0IdentitySlotInfo(
                Slot: slot,
                HasAuthorityKey: auth is not null,
                AuthorityKeyFp: auth?.Fingerprint ?? "",
                HasIdentity: id is not null,
                IdentityFp: id?.Fingerprint ?? "",
                Status: id?.Status ?? D0KeyStatus.None);
        }
    }

    /// <summary>Returns the authority public key in <paramref name="slot"/>, or null.</summary>
    public D0AuthorityPublicKey? GetAuthorityKey(int slot = 0)
    {
        if (!IsValidSlot(slot)) return null;
        lock (_lock) return _authorities[slot];
    }

    /// <summary>Returns the local identity in <paramref name="slot"/>, or null.</summary>
    public D0Identity? GetIdentity(int slot = 0)
    {
        if (!IsValidSlot(slot)) return null;
        lock (_lock) return _identities[slot];
    }

    /// <summary>
    /// DarkPlaces <c>crypto_getmykeyfp(slot)</c>: 44-char CA fingerprint if loaded, <c>""</c> if valid
    /// slot is empty, or <c>null</c> if <paramref name="slot"/> is out of range.
    /// </summary>
    public string? GetMyKeyFp(int slot)
    {
        if (!IsValidSlot(slot)) return null;
        lock (_lock) return _authorities[slot]?.Fingerprint ?? "";
    }

    /// <summary>
    /// DarkPlaces <c>crypto_getmyidfp(slot)</c>: 44-char player ID fingerprint if loaded, <c>""</c> if
    /// valid slot is empty, or <c>null</c> if <paramref name="slot"/> is out of range.
    /// </summary>
    public string? GetMyIdFp(int slot)
    {
        if (!IsValidSlot(slot)) return null;
        lock (_lock) return _identities[slot]?.Fingerprint ?? "";
    }

    /// <summary>
    /// DarkPlaces <c>crypto_getmyidstatus(slot)</c>: <c>-1</c> out of range, <c>0</c> none,
    /// <c>1</c> unsigned local keypair, <c>2</c> signed by trusted CA.
    /// </summary>
    public int GetMyIdStatus(int slot)
    {
        if (!IsValidSlot(slot)) return -1;
        lock (_lock) return (int)(_identities[slot]?.Status ?? D0KeyStatus.None);
    }

    /// <summary>Primary player identity fingerprint in slot 0, or empty string if none.</summary>
    public string PrimaryIdFp => GetMyIdFp(0) ?? "";

    /// <summary>Primary authority key fingerprint in slot 0, or empty string if none.</summary>
    public string PrimaryKeyFp => GetMyKeyFp(0) ?? "";

    /// <summary>Primary identity verification status in slot 0.</summary>
    public D0KeyStatus PrimaryStatus => (D0KeyStatus)Math.Max(0, GetMyIdStatus(0));

    // ---- loading from disk and VFS -------------------------------------------------------------

    /// <summary>
    /// Loads all <c>key_N.d0pk</c> and <c>key_N.d0sk</c> (falling back to <c>key_N.d0si</c>) files
    /// from <see cref="RootDirectory"/>. Missing directories or files are ignored cleanly.
    /// </summary>
    public void Load()
    {
        if (RootDirectory is null || !Directory.Exists(RootDirectory))
            return;

        lock (_lock)
        {
            for (int slot = 0; slot < MaxSlots; slot++)
            {
                string pkPath = Path.Combine(RootDirectory, $"key_{slot}.d0pk");
                if (File.Exists(pkPath))
                    TryLoadAuthorityFileUnlocked(slot, pkPath);

                string skPath = Path.Combine(RootDirectory, $"key_{slot}.d0sk");
                string siPath = Path.Combine(RootDirectory, $"key_{slot}.d0si");
                if (File.Exists(skPath))
                    TryLoadIdentityFileUnlocked(slot, skPath);
                else if (File.Exists(siPath))
                    TryLoadIdentityFileUnlocked(slot, siPath);
            }
        }
    }

    /// <summary>
    /// Loads any shipped <c>key_N.d0pk</c> authority keys from a mounted VFS (e.g. Xonotic's
    /// <c>key_0.d0pk</c>) into slots that do not already have an authority key loaded, and re-verifies
    /// any existing identity in those slots.
    /// </summary>
    public void LoadAuthorityKeysFromVfs(Func<string, byte[]?> readVfsFile)
    {
        ArgumentNullException.ThrowIfNull(readVfsFile);
        lock (_lock)
        {
            for (int slot = 0; slot < MaxSlots; slot++)
            {
                if (_authorities[slot] is not null)
                    continue;
                byte[]? bytes;
                try { bytes = readVfsFile($"key_{slot}.d0pk"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }

                if (bytes is null || bytes.Length == 0)
                    continue;
                if (D0KeyFormat.TryReadAuthorityPublicKey(bytes, out D0AuthorityPublicKey? key) && key is not null)
                {
                    _authorities[slot] = key;
                    if (_identities[slot] is { } existing)
                        _identities[slot] = existing.VerifyAgainst(key);
                    Log?.Invoke($"loaded authority key slot {slot} from game data (keyfp={key.Fingerprint})");
                }
            }
        }
    }

    // ---- key generation, saving, and importing -------------------------------------------------

    /// <summary>
    /// Generates a new local <c>d0_blind_id</c> identity in <paramref name="slot"/> and persists it
    /// atomically to <c>key_{slot}.d0sk</c> when <see cref="RootDirectory"/> is configured.
    /// If an identity already exists and <paramref name="overwrite"/> is false, returns the existing one.
    /// </summary>
    public D0Identity GenerateIdentity(int slot = 0, bool overwrite = false)
    {
        EnsureValidSlot(slot);
        lock (_lock)
        {
            if (!overwrite && _identities[slot] is { } existing)
                return existing;

            D0Identity created = D0BlindId.GenerateIdentity(_authorities[slot]);
            SaveIdentityUnlocked(slot, created);
            Log?.Invoke($"generated local identity in slot {slot} (idfp={created.Fingerprint}, status={created.Status})");
            return created;
        }
    }

    /// <summary>
    /// Stores an identity in <paramref name="slot"/> (verifying against any loaded authority key)
    /// and writes it atomically to user-private storage.
    /// </summary>
    public D0Identity SaveIdentity(D0Identity identity, int slot = 0)
    {
        ArgumentNullException.ThrowIfNull(identity);
        EnsureValidSlot(slot);
        lock (_lock)
        {
            D0Identity verified = identity.VerifyAgainst(_authorities[slot]);
            SaveIdentityUnlocked(slot, verified);
            return verified;
        }
    }

    /// <summary>
    /// Stores an authority public key (<c>key_{slot}.d0pk</c>), writes it atomically, and
    /// re-verifies any identity currently in <paramref name="slot"/>.
    /// </summary>
    public void SaveAuthorityKey(D0AuthorityPublicKey authorityKey, int slot = 0)
    {
        ArgumentNullException.ThrowIfNull(authorityKey);
        EnsureValidSlot(slot);
        lock (_lock)
        {
            _authorities[slot] = authorityKey;
            if (RootDirectory is not null)
                WriteFileAtomic(Path.Combine(RootDirectory, $"key_{slot}.d0pk"), authorityKey.ToBytes(), isSecret: false);
            if (_identities[slot] is { } existing)
                _identities[slot] = existing.VerifyAgainst(authorityKey);
        }
    }

    /// <summary>
    /// Imports an existing Xonotic <c>key_0.d0sk</c> / <c>key_0.d0si</c> (and optional <c>key_0.d0pk</c>)
    /// from disk, validates its cryptographic integrity, and writes it atomically into user-private storage.
    /// </summary>
    public D0Identity ImportIdentity(string secretKeyPath, string? publicKeyPath = null, int slot = 0)
    {
        if (string.IsNullOrWhiteSpace(secretKeyPath))
            throw new ArgumentException("Secret key path must not be empty.", nameof(secretKeyPath));
        EnsureValidSlot(slot);

        byte[] secretBytes = File.ReadAllBytes(secretKeyPath);
        byte[]? publicBytes = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(publicKeyPath))
            {
                publicBytes = File.ReadAllBytes(publicKeyPath);
            }
            else
            {
                string? dir = Path.GetDirectoryName(secretKeyPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string sibling = Path.Combine(dir, Path.GetFileNameWithoutExtension(secretKeyPath) + ".d0pk");
                    if (File.Exists(sibling))
                        publicBytes = File.ReadAllBytes(sibling);
                }
            }

            return ImportIdentityBytes(secretBytes, publicBytes ?? ReadOnlySpan<byte>.Empty, slot);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    /// <summary>
    /// Imports a secret identity buffer (and optional authority public key buffer) into <paramref name="slot"/>,
    /// validating both before persisting atomically.
    /// </summary>
    public D0Identity ImportIdentityBytes(ReadOnlySpan<byte> secretKeyBytes, ReadOnlySpan<byte> publicKeyBytes = default, int slot = 0)
    {
        EnsureValidSlot(slot);
        lock (_lock)
        {
            D0AuthorityPublicKey? auth = _authorities[slot];
            if (!publicKeyBytes.IsEmpty)
            {
                if (!D0KeyFormat.TryReadAuthorityPublicKey(publicKeyBytes, out D0AuthorityPublicKey? parsedAuth) || parsedAuth is null)
                    throw new InvalidDataException("Invalid d0_blind_id authority public key (.d0pk).");
                auth = parsedAuth;
            }

            if (!D0KeyFormat.TryReadIdentity(secretKeyBytes, auth, out D0Identity? identity) || identity is null)
                throw new InvalidDataException("Invalid d0_blind_id player identity (.d0sk / .d0si).");

            if (!publicKeyBytes.IsEmpty && auth is not null)
            {
                _authorities[slot] = auth;
                if (RootDirectory is not null)
                    WriteFileAtomic(Path.Combine(RootDirectory, $"key_{slot}.d0pk"), auth.ToBytes(), isSecret: false);
            }

            SaveIdentityUnlocked(slot, identity);
            Log?.Invoke($"imported identity into slot {slot} (idfp={identity.Fingerprint}, status={identity.Status})");
            return identity;
        }
    }

    /// <summary>
    /// Signs <paramref name="message"/> using the identity in <paramref name="slot"/> and returns
    /// the Base64 <c>X-D0-Blind-ID-Detached-Signature</c> header value, or null if the slot is empty.
    /// </summary>
    public string? SignDetached(int slot, ReadOnlySpan<byte> message)
    {
        D0Identity? identity = GetIdentity(slot);
        return identity is null ? null : D0BlindId.SignDetached(identity, message);
    }

    /// <summary>
    /// Finds the best local key slot matching any of the server's advertised authority fingerprints,
    /// falling back to <paramref name="preferredSlot"/> if loaded.
    /// </summary>
    public (int Slot, D0AuthorityPublicKey? Authority, D0Identity? Identity) SelectForPeer(
        IReadOnlyList<string>? serverAuthorityFps,
        int preferredSlot = 0)
    {
        lock (_lock)
        {
            if (serverAuthorityFps is { Count: > 0 })
            {
                for (int slot = 0; slot < MaxSlots; slot++)
                {
                    D0AuthorityPublicKey? auth = _authorities[slot];
                    if (auth is null) continue;
                    foreach (string fp in serverAuthorityFps)
                    {
                        if (string.Equals(auth.Fingerprint, fp, StringComparison.Ordinal))
                            return (slot, auth, _identities[slot]);
                    }
                }
            }

            int fallback = IsValidSlot(preferredSlot) ? preferredSlot : 0;
            return (fallback, _authorities[fallback], _identities[fallback]);
        }
    }

    // ---- peer host-key cache (crypto_getkeyfp / getidfp / getencryptlevel / getidstatus) -------

    /// <summary>Records negotiated crypto metadata for <paramref name="address"/>.</summary>
    public void RecordPeerCrypto(string address, PeerCryptoInfo info)
    {
        string normalized = NormalizePeerAddress(address);
        if (normalized.Length == 0) return;
        _peers[normalized] = info;
    }

    /// <summary>Looks up cached or live crypto metadata for <paramref name="address"/>.</summary>
    public bool TryGetPeerCrypto(string address, out PeerCryptoInfo info)
    {
        string normalized = NormalizePeerAddress(address);
        if (normalized.Length == 0)
        {
            info = default;
            return false;
        }
        return _peers.TryGetValue(normalized, out info);
    }

    /// <summary>Removes cached crypto metadata for <paramref name="address"/>.</summary>
    public void ClearPeerCrypto(string address)
    {
        string normalized = NormalizePeerAddress(address);
        if (normalized.Length > 0)
            _peers.TryRemove(normalized, out _);
    }

    /// <summary>Clears all cached peer host-key entries.</summary>
    public void ClearAllPeerCrypto() => _peers.Clear();

    /// <summary>
    /// Normalizes a server address (e.g. <c>"192.0.2.1"</c> -> <c>"192.0.2.1:26000"</c>,
    /// <c>"[::1]:26001"</c> -> <c>"[::1]:26001"</c>) for consistent peer cache lookup.
    /// </summary>
    public static string NormalizePeerAddress(string? address, int defaultPort = 26000)
    {
        if (string.IsNullOrWhiteSpace(address))
            return "";
        string trimmed = address.Trim();
        if (trimmed.StartsWith("udp ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[4..].Trim();

        if (trimmed.StartsWith('['))
        {
            int close = trimmed.IndexOf(']');
            if (close < 0) return trimmed.ToLowerInvariant();
            if (close + 1 < trimmed.Length && trimmed[close + 1] == ':')
                return trimmed.ToLowerInvariant();
            return $"{trimmed.ToLowerInvariant()}:{defaultPort}";
        }

        int firstColon = trimmed.IndexOf(':');
        int lastColon = trimmed.LastIndexOf(':');
        if (firstColon > 0 && firstColon == lastColon)
            return trimmed.ToLowerInvariant();

        if (IPAddress.TryParse(trimmed, out IPAddress? ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return $"[{ip}]:{defaultPort}";

        return $"{trimmed.ToLowerInvariant()}:{defaultPort}";
    }

    // ---- internal file I/O helpers -------------------------------------------------------------

    private void SaveIdentityUnlocked(int slot, D0Identity identity)
    {
        _identities[slot] = identity;
        if (RootDirectory is null)
            return;

        byte[] secretBytes = identity.ToSecretBytes();
        try
        {
            WriteFileAtomic(Path.Combine(RootDirectory, $"key_{slot}.d0sk"), secretBytes, isSecret: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    private void TryLoadAuthorityFileUnlocked(int slot, string path)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (D0KeyFormat.TryReadAuthorityPublicKey(bytes, out D0AuthorityPublicKey? key) && key is not null)
                _authorities[slot] = key;
            else
                Log?.Invoke($"ignored invalid authority key file for slot {slot}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke($"could not read authority key for slot {slot}: {e.Message}");
        }
    }

    private void TryLoadIdentityFileUnlocked(int slot, string path)
    {
        byte[]? bytes = null;
        try
        {
            bytes = File.ReadAllBytes(path);
            if (D0KeyFormat.TryReadIdentity(bytes, _authorities[slot], out D0Identity? id) && id is not null)
                _identities[slot] = id;
            else
                Log?.Invoke($"ignored invalid identity key file for slot {slot}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke($"could not read identity key for slot {slot}: {e.Message}");
        }
        finally
        {
            if (bytes is not null)
                CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static void WriteFileAtomic(string destinationPath, byte[] data, bool isSecret)
    {
        string dir = Path.GetDirectoryName(destinationPath)!;
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (!OperatingSystem.IsWindows() && isSecret)
            {
                WriteUnixPrivateFile(tempPath, data);
            }
            else
            {
                using var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
                fs.Write(data, 0, data.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { /* best effort cleanup */ }
            throw;
        }
    }

    [UnsupportedOSPlatform("windows")]
    private static void WriteUnixPrivateFile(string path, byte[] data)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.WriteThrough,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using var fs = new FileStream(path, options);
        fs.Write(data, 0, data.Length);
        fs.Flush(flushToDisk: true);
    }

    private static bool IsValidSlot(int slot) => slot is >= 0 and < MaxSlots;

    private static void EnsureValidSlot(int slot)
    {
        if (!IsValidSlot(slot))
            throw new ArgumentOutOfRangeException(nameof(slot), $"Key slot must be between 0 and {MaxSlots - 1}.");
    }
}
