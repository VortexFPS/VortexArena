using System.Security.Cryptography;

namespace VortexArena.Formats;

/// <summary>SHA-256 over many small values. Each call into the system's hash costs about as much as hashing a hundred bytes, so
/// the values are gathered first. The result is that of hashing the same bytes one after another.</summary>
public sealed class BufferedHash : IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly byte[] _buffer = new byte[8192];
    private int _used;

    public void AppendData(ReadOnlySpan<byte> data)
    {
        if (data.Length > _buffer.Length - _used) Flush();
        if (data.Length > _buffer.Length)
        {
            _hash.AppendData(data);
            return;
        }
        data.CopyTo(_buffer.AsSpan(_used));
        _used += data.Length;
    }

    public byte[] GetHashAndReset()
    {
        Flush();
        return _hash.GetHashAndReset();
    }

    private void Flush()
    {
        if (_used > 0) _hash.AppendData(_buffer, 0, _used);
        _used = 0;
    }

    public void Dispose() => _hash.Dispose();
}
