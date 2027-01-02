using System.Numerics;
using System.Security.Cryptography;

namespace VortexArena.Net;

/// <summary>
/// ECDSA on NIST P-256. A desktop uses the system's. .NET has no ECDsa in a browser, so there the arithmetic is done
/// here, and keys and signatures are the same bytes: a player made in a browser is verified by any server.
/// <para>BigInteger does not run in constant time. The point is blinded with a random factor for each
/// signature, which is enough for a game identity but not a general-purpose signer. Never use it where the system's
/// exists.</para>
/// </summary>
public static class P256
{
    /// <summary>A key object to import into.</summary>
    public static ECDsa Create() => OperatingSystem.IsBrowser() ? new ManagedP256() : ECDsa.Create();

    /// <summary>A new random key.</summary>
    public static ECDsa Generate()
    {
        if (!OperatingSystem.IsBrowser())
            return ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = new ManagedP256();
        key.GenerateKey(ECCurve.NamedCurves.nistP256);
        return key;
    }
}

/// <summary>P-256 in managed code. Public so the tests can hold it against the system's.</summary>
public sealed class ManagedP256 : ECDsa
{
    private static BigInteger Hex(string s) => BigInteger.Parse("0" + s, System.Globalization.NumberStyles.HexNumber);
    private static readonly BigInteger P = Hex("FFFFFFFF00000001000000000000000000000000FFFFFFFFFFFFFFFFFFFFFFFF");
    private static readonly BigInteger N = Hex("FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551");
    private static readonly BigInteger B = Hex("5AC635D8AA3A93E7B3EBBD55769886BC651D06B0CC53B0F63BCE3C3E27D2604B");
    private static readonly Point G = new(
        Hex("6B17D1F2E12C4247F8BCE6E563A440F277037D812DEB33A0F4A13945D898C296"),
        Hex("4FE342E2FE1A7F9B8EE7EB4A7C0F9E162BCE33576B315ECECBB6406837BF51F5"), BigInteger.One);

    /// <summary>Jacobian: x = X/Z², y = Y/Z³. Z = 0 is the point at infinity.</summary>
    private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z);

    private BigInteger _d;      // zero when only the public half is known
    private Point? _q;

    public ManagedP256() => KeySizeValue = 256;

    public override KeySizes[] LegalKeySizes => [new KeySizes(256, 256, 0)];

    public override void GenerateKey(ECCurve curve)
    {
        RequireCurve(curve);
        _d = RandomScalar();
        _q = Affine(Multiply(G, _d));
    }

    public override void ImportParameters(ECParameters parameters)
    {
        RequireCurve(parameters.Curve);
        BigInteger d = BigInteger.Zero;
        if (parameters.D is { } secret)
        {
            d = Read(secret);
            if (secret.Length != 32 || d.IsZero || d >= N)
                throw new CryptographicException("The private key is not one of P-256.");
        }
        Point q;
        if (parameters.Q.X is { } x && parameters.Q.Y is { } y)
        {
            q = new Point(Read(x), Read(y), BigInteger.One);
            if (x.Length != 32 || y.Length != 32 || q.X >= P || q.Y >= P
                || Mod(q.Y * q.Y - (q.X * q.X * q.X - 3 * q.X + B), P) != 0)
                throw new CryptographicException("The public key is not a point of P-256.");
            if (!d.IsZero && Affine(Multiply(G, d)) != q)
                throw new CryptographicException("The public key does not belong to the private key.");
        }
        else if (!d.IsZero)
            q = Affine(Multiply(G, d));
        else
            throw new CryptographicException("There is no key to import.");
        _d = d;
        _q = q;
    }

    public override ECParameters ExportParameters(bool includePrivateParameters)
    {
        Point q = Key();
        if (includePrivateParameters && _d.IsZero)
            throw new CryptographicException("Only the public key is known.");
        return new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = Write(q.X), Y = Write(q.Y) },
            D = includePrivateParameters ? Write(_d) : null,
        };
    }

    public override byte[] SignHash(byte[] hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (_d.IsZero)
            throw new CryptographicException("There is no private key to sign with.");
        BigInteger e = Digest(hash);
        while (true)
        {
            BigInteger k = RandomScalar();
            BigInteger r = Mod(Affine(Multiply(G, k)).X, N);
            if (r.IsZero) continue;
            BigInteger s = Mod(BigInteger.ModPow(k, N - 2, N) * (e + r * _d), N);
            if (s.IsZero) continue;
            return [.. Write(r), .. Write(s)];
        }
    }

    public override bool VerifyHash(byte[] hash, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(hash);
        ArgumentNullException.ThrowIfNull(signature);
        Point q = Key();
        if (signature.Length != 64) return false;
        BigInteger r = Read(signature.AsSpan(0, 32)), s = Read(signature.AsSpan(32));
        if (r.IsZero || s.IsZero || r >= N || s >= N) return false;
        BigInteger w = BigInteger.ModPow(s, N - 2, N);
        Point sum = Add(Multiply(G, Mod(Digest(hash) * w, N)), Multiply(q, Mod(r * w, N)));
        return !sum.Z.IsZero && Mod(Affine(sum).X, N) == r;
    }

    protected override void Dispose(bool disposing)
    {
        _d = BigInteger.Zero;
        _q = null;
        base.Dispose(disposing);
    }

    private Point Key() => _q ?? throw new CryptographicException("There is no key.");

    private static void RequireCurve(ECCurve curve)
    {
        if (!curve.IsNamed || (curve.Oid.Value is { } oid ? oid != "1.2.840.10045.3.1.7" : curve.Oid.FriendlyName != "nistP256"))
            throw new CryptographicException("Only P-256 is supported here.");
    }

    private static BigInteger Mod(BigInteger v, BigInteger m)
    {
        BigInteger r = BigInteger.Remainder(v, m);
        return r.Sign < 0 ? r + m : r;
    }

    private static BigInteger Read(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: true);

    private static byte[] Write(BigInteger v)
    {
        var bytes = new byte[32];
        int size = v.GetByteCount(isUnsigned: true);
        v.TryWriteBytes(bytes.AsSpan(32 - size), out _, isUnsigned: true, isBigEndian: true);
        return bytes;
    }

    /// <summary>The leftmost 256 bits of a hash.</summary>
    private static BigInteger Digest(byte[] hash) => Read(hash.AsSpan(0, Math.Min(hash.Length, 32)));

    private static BigInteger RandomScalar()
    {
        Span<byte> bytes = stackalloc byte[32];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            BigInteger v = Read(bytes);
            if (!v.IsZero && v < N) return v;
        }
    }

    private static Point Affine(Point p)
    {
        if (p.Z.IsZero) throw new CryptographicException("The point at infinity has no coordinates.");
        BigInteger i = BigInteger.ModPow(p.Z, P - 2, P), i2 = Mod(i * i, P);
        return new Point(Mod(p.X * i2, P), Mod(p.Y * Mod(i2 * i, P), P), BigInteger.One);
    }

    private static Point Double(Point p)
    {
        if (p.Z.IsZero || p.Y.IsZero) return default;
        BigInteger d = Mod(p.Z * p.Z, P), g = Mod(p.Y * p.Y, P), b = Mod(p.X * g, P);
        BigInteger a = Mod(3 * (p.X - d) * (p.X + d), P);
        BigInteger x = Mod(a * a - 8 * b, P);
        return new Point(x, Mod(a * (4 * b - x) - 8 * g * g, P), Mod(2 * p.Y * p.Z, P));
    }

    private static Point Add(Point p, Point q)
    {
        if (p.Z.IsZero) return q;
        if (q.Z.IsZero) return p;
        BigInteger pz = Mod(p.Z * p.Z, P), qz = Mod(q.Z * q.Z, P);
        BigInteger u1 = Mod(p.X * qz, P), u2 = Mod(q.X * pz, P);
        BigInteger s1 = Mod(p.Y * Mod(q.Z * qz, P), P), s2 = Mod(q.Y * Mod(p.Z * pz, P), P);
        if (u1 == u2) return s1 == s2 ? Double(p) : default;
        BigInteger h = Mod(u2 - u1, P), r = Mod(s2 - s1, P), hh = Mod(h * h, P), hhh = Mod(h * hh, P), v = Mod(u1 * hh, P);
        BigInteger x = Mod(r * r - hhh - 2 * v, P);
        return new Point(x, Mod(r * (v - x) - s1 * hhh, P), Mod(Mod(p.Z * q.Z, P) * h, P));
    }

    /// <summary>A Montgomery ladder over all 256 bits, from a point scaled by a random factor.</summary>
    private static Point Multiply(Point p, BigInteger k)
    {
        BigInteger z = RandomScalar(), z2 = Mod(z * z, P);
        Point b = new(Mod(p.X * z2, P), Mod(p.Y * Mod(z2 * z, P), P), Mod(p.Z * z, P)), a = default;
        byte[] bits = Write(k);
        for (int i = 0; i < 256; i++)
        {
            if ((bits[i >> 3] >> (7 - (i & 7)) & 1) == 0) { b = Add(a, b); a = Double(a); }
            else { a = Add(a, b); b = Double(b); }
        }
        return a;
    }
}
