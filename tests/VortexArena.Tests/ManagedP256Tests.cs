using System.Security.Cryptography;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>The browser's ECDSA against the system's: same keys, same signatures, in both directions.</summary>
public class ManagedP256Tests
{
    private const DSASignatureFormat Format = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;

    [Fact]
    public void Signs_What_The_System_Verifies_And_The_Other_Way()
    {
        for (int i = 0; i < 12; i++)
        {
            using var ours = new ManagedP256();
            ours.GenerateKey(ECCurve.NamedCurves.nistP256);
            using var system = ECDsa.Create();
            system.ImportPkcs8PrivateKey(ours.ExportPkcs8PrivateKey(), out _);
            Assert.Equal(system.ExportSubjectPublicKeyInfo(), ours.ExportSubjectPublicKeyInfo());

            byte[] text = RandomNumberGenerator.GetBytes(32);
            byte[] a = ours.SignData(text, HashAlgorithmName.SHA256, Format), b = system.SignData(text, HashAlgorithmName.SHA256, Format);
            Assert.Equal(64, a.Length);
            Assert.True(system.VerifyData(text, a, HashAlgorithmName.SHA256, Format));
            Assert.True(ours.VerifyData(text, b, HashAlgorithmName.SHA256, Format));
            byte[] hash = SHA512.HashData(text);
            Assert.True(system.VerifyHash(hash, ours.SignHash(hash)));

            a[i] ^= 1;
            Assert.False(ours.VerifyData(text, a, HashAlgorithmName.SHA256, Format));
            text[0] ^= 1;
            Assert.False(ours.VerifyData(text, b, HashAlgorithmName.SHA256, Format));
        }
    }

    [Fact]
    public void Loads_A_Key_The_System_Made()
    {
        using var system = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ours = new ManagedP256();
        ours.ImportPkcs8PrivateKey(system.ExportPkcs8PrivateKey(), out _);
        Assert.Equal(system.ExportSubjectPublicKeyInfo(), ours.ExportSubjectPublicKeyInfo());
        using var half = new ManagedP256();
        half.ImportSubjectPublicKeyInfo(system.ExportSubjectPublicKeyInfo(), out _);
        byte[] text = [1, 2, 3];
        Assert.True(half.VerifyData(text, ours.SignData(text, HashAlgorithmName.SHA256, Format), HashAlgorithmName.SHA256, Format));
        Assert.Throws<CryptographicException>(() => half.SignData(text, HashAlgorithmName.SHA256, Format));
    }

    [Fact]
    public void Refuses_Bad_Keys_And_Signatures()
    {
        using var ours = new ManagedP256();
        ECParameters p;
        using (var system = ECDsa.Create(ECCurve.NamedCurves.nistP256)) p = system.ExportParameters(false);
        ours.ImportParameters(p);
        Assert.False(ours.VerifyHash(new byte[32], new byte[64]));
        Assert.False(ours.VerifyHash(new byte[32], new byte[63]));
        p.Q.X![5] ^= 1;
        Assert.Throws<CryptographicException>(() => new ManagedP256().ImportParameters(p));
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.ThrowsAny<CryptographicException>(() => new ManagedP256().ImportSubjectPublicKeyInfo(other.ExportSubjectPublicKeyInfo(), out _));
    }
}
