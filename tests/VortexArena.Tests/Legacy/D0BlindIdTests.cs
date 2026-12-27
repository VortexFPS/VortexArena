using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using VortexArena.Legacy.Crypto;
using Xunit;

namespace VortexArena.Tests.Legacy;

public sealed class D0BlindIdTests : IDisposable
{
    private readonly string _tempDir;

    public D0BlindIdTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "vortex_d0_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void DefaultGroup_IsValidSafePrimeSubgroup()
    {
        D0SchnorrGroup g = D0BlindId.DefaultGroup;
        Assert.True(g.Prime.GetBitLength() >= 1024);
        Assert.False(g.Prime.IsEven);
        Assert.Equal((g.Prime - BigInteger.One) >> 1, g.Order);
        Assert.Equal(BigInteger.One, BigInteger.ModPow(g.Generator, g.Order, g.Prime));
        Assert.True(g.IsValidPublicElement(g.Generator));
        Assert.False(g.IsValidPublicElement(BigInteger.One));
        Assert.False(g.IsValidPublicElement(g.Prime - BigInteger.One));
    }

    [Fact]
    public void KeyGeneration_Fingerprints_AreDarkPlaces44CharBase64Sha256()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        D0Identity id = D0BlindId.GenerateIdentity(ca.PublicKey);

        // DarkPlaces crypto_keyfp / crypto_idfp: 44-char standard base64 of 32-byte SHA-256 digest.
        Assert.Equal(44, ca.PublicKey.Fingerprint.Length);
        Assert.Equal(44, id.Fingerprint.Length);
        Assert.EndsWith("=", ca.PublicKey.Fingerprint);
        Assert.EndsWith("=", id.Fingerprint);

        byte[] decodedKeyHash = Convert.FromBase64String(ca.PublicKey.Fingerprint);
        byte[] decodedIdHash = Convert.FromBase64String(id.Fingerprint);
        Assert.Equal(32, decodedKeyHash.Length);
        Assert.Equal(32, decodedIdHash.Length);

        // Must match SHA-256 of canonical binary public buffers exactly.
        Assert.Equal(SHA256.HashData(ca.PublicKey.ToBytes()), decodedKeyHash);
        Assert.Equal(SHA256.HashData(id.ToPublicIdBytes()), decodedIdHash);
        Assert.Equal(D0KeyStatus.Unsigned, id.Status);
    }

    [Fact]
    public void BinaryRoundTrip_AuthorityAndIdentity_UnsignedAndCaSigned()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        D0AuthorityKeyPair otherCa = D0BlindId.GenerateAuthority();
        D0Identity unsignedId = D0BlindId.GenerateIdentity(ca.PublicKey);
        D0Identity signedId = ca.SignIdentity(unsignedId);

        Assert.Equal(D0KeyStatus.Unsigned, unsignedId.Status);
        Assert.Equal(D0KeyStatus.Signed, signedId.Status);
        Assert.Equal(unsignedId.Fingerprint, signedId.Fingerprint);
        Assert.NotNull(signedId.CaSignature);
        Assert.True(D0BlindId.VerifyIdentitySignature(signedId.PublicId, signedId.CaSignature!, ca.PublicKey));
        Assert.False(D0BlindId.VerifyIdentitySignature(signedId.PublicId, signedId.CaSignature!, otherCa.PublicKey));

        // Authority key binary round-trip preserves exact bytes and fingerprint.
        byte[] pkBytes = ca.PublicKey.ToBytes();
        Assert.True(D0KeyFormat.TryReadAuthorityPublicKey(pkBytes, out D0AuthorityPublicKey? parsedPk));
        Assert.NotNull(parsedPk);
        Assert.Equal(ca.PublicKey.Fingerprint, parsedPk!.Fingerprint);
        Assert.Equal(pkBytes, parsedPk.ToBytes());

        // Unsigned identity binary round-trip.
        byte[] unsignedBytes = unsignedId.ToSecretBytes();
        Assert.True(D0KeyFormat.TryReadIdentity(unsignedBytes, parsedPk, out D0Identity? parsedUnsigned));
        Assert.NotNull(parsedUnsigned);
        Assert.Equal(unsignedId.Fingerprint, parsedUnsigned!.Fingerprint);
        Assert.Equal(D0KeyStatus.Unsigned, parsedUnsigned.Status);

        // Signed identity binary round-trip against matching CA -> Signed (2).
        byte[] signedBytes = signedId.ToSecretBytes();
        Assert.True(D0KeyFormat.TryReadIdentity(signedBytes, parsedPk, out D0Identity? parsedSigned));
        Assert.NotNull(parsedSigned);
        Assert.Equal(signedId.Fingerprint, parsedSigned!.Fingerprint);
        Assert.Equal(D0KeyStatus.Signed, parsedSigned.Status);

        // Same signed identity loaded against wrong CA or null CA -> downgraded to Unsigned (1).
        Assert.True(D0KeyFormat.TryReadIdentity(signedBytes, otherCa.PublicKey, out D0Identity? wrongCaParsed));
        Assert.Equal(D0KeyStatus.Unsigned, wrongCaParsed!.Status);
        Assert.True(D0KeyFormat.TryReadIdentity(signedBytes, authorityKey: null, out D0Identity? noCaParsed));
        Assert.Equal(D0KeyStatus.Unsigned, noCaParsed!.Status);
    }

    [Fact]
    public void UpstreamFormats_RsaAuthorityAndLegacyD0si_ParseAndFingerprintCleanly()
    {
        // Construct a synthetic upstream-style RSA+Schnorr key_0.d0pk: (rsa_n, rsa_e, p, g).
        D0SchnorrGroup g = D0BlindId.DefaultGroup;
        byte[] modBytes = new byte[128];
        RandomNumberGenerator.Fill(modBytes);
        modBytes[0] |= 0x80;
        modBytes[^1] |= 0x01;
        var rsaN = new BigInteger(modBytes, isUnsigned: true, isBigEndian: true);
        var rsaE = new BigInteger(65537);

        using var pkMs = new MemoryStream();
        D0KeyFormat.WriteBigInt(pkMs, rsaN);
        D0KeyFormat.WriteBigInt(pkMs, rsaE);
        D0KeyFormat.WriteBigInt(pkMs, g.Prime);
        D0KeyFormat.WriteBigInt(pkMs, g.Generator);
        byte[] rawPk = pkMs.ToArray();

        Assert.True(D0KeyFormat.TryReadAuthorityPublicKey(rawPk, out D0AuthorityPublicKey? parsedRsaPk));
        Assert.NotNull(parsedRsaPk);
        Assert.True(parsedRsaPk!.IsRsaAuthority);
        Assert.Equal(D0KeyFormat.ComputeFingerprint64(rawPk), parsedRsaPk.Fingerprint);
        Assert.Equal(rawPk, parsedRsaPk.ToBytes());

        // Construct a legacy .d0si buffer: (publicId, privateExponent).
        BigInteger priv = D0BlindId.GenerateRandomScalar(g.Order);
        BigInteger pub = BigInteger.ModPow(g.Generator, priv, g.Prime);
        using var siMs = new MemoryStream();
        D0KeyFormat.WriteBigInt(siMs, pub);
        D0KeyFormat.WriteBigInt(siMs, priv);
        byte[] rawSi = siMs.ToArray();

        Assert.True(D0KeyFormat.TryReadIdentity(rawSi, parsedRsaPk, out D0Identity? parsedSi));
        Assert.NotNull(parsedSi);
        Assert.Equal(D0KeyFormat.ComputePublicIdFingerprint(pub), parsedSi!.Fingerprint);
        Assert.Equal(D0KeyStatus.Unsigned, parsedSi.Status);
    }

    [Fact]
    public void MalformedBuffers_ReturnFalseWithoutThrowing()
    {
        Assert.False(D0KeyFormat.TryReadAuthorityPublicKey(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(D0KeyFormat.TryReadAuthorityPublicKey(new byte[] { 0x00, 0x05, 0x01 }, out _));
        Assert.False(D0KeyFormat.TryReadIdentity(ReadOnlySpan<byte>.Empty, null, out _));
        Assert.False(D0KeyFormat.TryReadIdentity("D0SK\x99\x00"u8, null, out _));

        // Corrupt a valid signed key buffer: wrong public/private pair must fail parsing.
        D0Identity id = D0BlindId.GenerateIdentity();
        byte[] bytes = id.ToSecretBytes();
        bytes[^1] ^= 0xFF;
        Assert.False(D0KeyFormat.TryReadIdentity(bytes, null, out _));
    }

    [Fact]
    public void DetachedSignature_SignsVerifiesAndRejectsTampering()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        D0Identity unsignedId = D0BlindId.GenerateIdentity(ca.PublicKey);
        D0Identity signedId = ca.SignIdentity(unsignedId);
        byte[] body = Encoding.UTF8.GetBytes("V 1\nR VortexArena\n");

        // Signed identity detached signature verifies with Signed status against matching CA.
        string signedHeader = D0BlindId.SignDetached(signedId, body);
        Assert.True(D0BlindId.VerifyDetached(body, signedHeader, ca.PublicKey, out string fp, out D0KeyStatus status));
        Assert.Equal(signedId.Fingerprint, fp);
        Assert.Equal(D0KeyStatus.Signed, status);

        // Unsigned identity detached signature verifies with Unsigned status.
        string unsignedHeader = D0BlindId.SignDetached(unsignedId, body);
        Assert.True(D0BlindId.VerifyDetached(body, unsignedHeader, ca.PublicKey, out string ufp, out D0KeyStatus ustatus));
        Assert.Equal(unsignedId.Fingerprint, ufp);
        Assert.Equal(D0KeyStatus.Unsigned, ustatus);

        // Modified body fails verification.
        byte[] tamperedBody = Encoding.UTF8.GetBytes("V 1\nR Tampered\n");
        Assert.False(D0BlindId.VerifyDetached(tamperedBody, signedHeader, ca.PublicKey, out _, out _));

        // Modified primary Schnorr signature bytes fail verification completely.
        byte[] sigRaw = Convert.FromBase64String(signedHeader);
        sigRaw[sigRaw.Length / 2] ^= 0x55;
        string tamperedPrimary = Convert.ToBase64String(sigRaw);
        Assert.False(D0BlindId.VerifyDetached(body, tamperedPrimary, ca.PublicKey, out _, out _));

        // Modified trailing CA signature bytes can NEVER produce Signed (2) status.
        byte[] caTamperedRaw = Convert.FromBase64String(signedHeader);
        caTamperedRaw[^2] ^= 0x55;
        string tamperedCa = Convert.ToBase64String(caTamperedRaw);
        if (D0BlindId.VerifyDetached(body, tamperedCa, ca.PublicKey, out _, out D0KeyStatus caTamperedStatus))
            Assert.Equal(D0KeyStatus.Unsigned, caTamperedStatus);

        // Garbage base64 fails cleanly.
        Assert.False(D0BlindId.VerifyDetached(body, "not-valid-base64!!!", ca.PublicKey, out _, out _));
    }

    [Fact]
    public void IdentityStore_AtomicSaveLoadImport_VfsAuthorities_AndNoSecretLeaks()
    {
        D0AuthorityKeyPair ca = D0BlindId.GenerateAuthority();
        var logs = new List<string>();
        var store = new LegacyIdentityStore(_tempDir) { Log = logs.Add };

        // Empty slot semantics match DarkPlaces crypto_getmy*.
        Assert.Equal("", store.GetMyKeyFp(0));
        Assert.Equal("", store.GetMyIdFp(0));
        Assert.Equal(0, store.GetMyIdStatus(0));
        Assert.Null(store.GetMyKeyFp(-1));
        Assert.Null(store.GetMyKeyFp(16));
        Assert.Null(store.GetMyIdFp(99));
        Assert.Equal(-1, store.GetMyIdStatus(99));

        // Save CA + generate local identity + persist atomically.
        store.SaveAuthorityKey(ca.PublicKey, slot: 0);
        D0Identity generated = store.GenerateIdentity(slot: 0);
        Assert.Equal(D0KeyStatus.Unsigned, generated.Status);
        Assert.True(File.Exists(Path.Combine(_tempDir, "key_0.d0pk")));
        Assert.True(File.Exists(Path.Combine(_tempDir, "key_0.d0sk")));
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        // Non-overwrite returns existing key unchanged.
        D0Identity same = store.GenerateIdentity(slot: 0, overwrite: false);
        Assert.Equal(generated.Fingerprint, same.Fingerprint);

        // Sign identity externally, write to staging files, and import cleanly into slot 1.
        string stageDir = Path.Combine(_tempDir, "import_src");
        Directory.CreateDirectory(stageDir);
        D0Identity signed = ca.SignIdentity(generated);
        string srcPk = Path.Combine(stageDir, "key_0.d0pk");
        string srcSk = Path.Combine(stageDir, "key_0.d0sk");
        File.WriteAllBytes(srcPk, ca.PublicKey.ToBytes());
        File.WriteAllBytes(srcSk, signed.ToSecretBytes());

        D0Identity imported = store.ImportIdentity(srcSk, slot: 1); // auto-discovers sibling .d0pk
        Assert.Equal(signed.Fingerprint, imported.Fingerprint);
        Assert.Equal(D0KeyStatus.Signed, imported.Status);
        Assert.Equal(2, store.GetMyIdStatus(1));
        Assert.Equal(ca.PublicKey.Fingerprint, store.GetMyKeyFp(1));

        // Reload fresh store from disk: slots 0 and 1 round-trip cleanly.
        var reloaded = new LegacyIdentityStore(_tempDir);
        reloaded.Load();
        Assert.Equal(generated.Fingerprint, reloaded.GetMyIdFp(0));
        Assert.Equal(1, reloaded.GetMyIdStatus(0));
        Assert.Equal(signed.Fingerprint, reloaded.GetMyIdFp(1));
        Assert.Equal(2, reloaded.GetMyIdStatus(1));

        // Load shipped authority from VFS into empty slot 2 and verify re-verification.
        var vfsStore = new LegacyIdentityStore();
        vfsStore.SaveIdentity(signed, slot: 0);
        Assert.Equal(1, vfsStore.GetMyIdStatus(0)); // unsigned until authority is loaded
        vfsStore.LoadAuthorityKeysFromVfs(name => name == "key_0.d0pk" ? ca.PublicKey.ToBytes() : null);
        Assert.Equal(2, vfsStore.GetMyIdStatus(0)); // upgraded to Signed once CA loaded!

        // Peer cache normalization ("192.0.2.1" == "192.0.2.1:26000").
        var peer = new PeerCryptoInfo(ca.PublicKey.Fingerprint, signed.Fingerprint, 2, 2, true);
        reloaded.RecordPeerCrypto("192.0.2.1", peer);
        Assert.True(reloaded.TryGetPeerCrypto("192.0.2.1:26000", out PeerCryptoInfo got));
        Assert.Equal(peer, got);
        Assert.Equal("2 AES256", got.EncryptLevelString);

        // Security audit: ToString() and store logs must NEVER contain the private exponent or raw secret hex.
        string secretHex = Convert.ToHexString(signed.ToSecretBytes());
        string combinedPublicText = string.Join("\n", logs) + "\n" + signed + "\n" + ca + "\n" + ca.PublicKey;
        Assert.DoesNotContain(secretHex[..32], combinedPublicText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(signed.PublicId.ToString("X"), combinedPublicText, StringComparison.OrdinalIgnoreCase);
    }
}
