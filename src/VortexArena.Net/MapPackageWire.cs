using Conductor.Protocol;

namespace VortexArena.Net;

/// <summary>
/// Server-advertised download metadata for the active map's <c>.pk3</c> package.
/// Sent via <c>NetControl.MapPackageInfo</c> (<see cref="MapPackageWire.Control"/>) only to clients that
/// advertised <see cref="HandshakeWire.ClientFeatures.MapPackageInfo"/>, preserving 100% wire backwards
/// compatibility without changing <c>NetProtocol.ProtocolVersion</c> or <c>BuildParity</c>.
/// </summary>
public sealed record MapPackageInfo(
    string MapName,
    string FileName,
    string Sha256,
    long SizeBytes,
    string DownloadUrl);

/// <summary>
/// Wire codec for the optional <c>NetControl.MapPackageInfo</c> server-to-client message.
///
/// <para>Layout after the <see cref="Control"/> byte:</para>
/// <list type="bullet">
///   <item><c>u8 version</c> (<see cref="Version"/> = 1)</item>
///   <item><c>string mapName</c> (active map stem)</item>
///   <item><c>string fileName</c> (safe single <c>.pk3</c> file name)</item>
///   <item><c>string sha256</c> (64 lowercase hex chars, or empty when omitted)</item>
///   <item><c>u32 sizeLo, u32 sizeHi</c> (64-bit unsigned byte length)</item>
///   <item><c>string downloadUrl</c> (validated HTTPS download URL)</item>
/// </list>
/// Trailing bytes after the v1 fields are ignored on read so future versions can append optional fields.
/// </summary>
public static class MapPackageWire
{
    /// <summary>Top-level <c>NetControl</c> byte mirrored in <c>game/net/NetProtocol.cs</c>.</summary>
    public const byte Control = 56;

    /// <summary>Current wire layout version.</summary>
    public const byte Version = 1;

    /// <summary>Maximum map name length accepted on the wire.</summary>
    public const int MaxMapNameLength = 128;

    /// <summary>Write a full packet including the leading <see cref="Control"/> byte.</summary>
    public static void WritePacket(BitWriter w, MapPackageInfo info)
    {
        w.WriteByte(Control);
        WriteBody(w, info);
    }

    /// <summary>Write the payload after the <see cref="Control"/> byte.</summary>
    public static void WriteBody(BitWriter w, MapPackageInfo info)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(info);

        w.WriteByte(Version);
        w.WriteString(info.MapName ?? "");
        w.WriteString(info.FileName ?? "");
        w.WriteString(info.Sha256 ?? "");
        ulong size = info.SizeBytes > 0 ? (ulong)info.SizeBytes : 0UL;
        w.WriteULong((uint)(size & 0xFFFFFFFFUL));
        w.WriteULong((uint)(size >> 32));
        w.WriteString(info.DownloadUrl ?? "");
    }

    /// <summary>Decode a full packet including the leading <see cref="Control"/> byte. Returns null if malformed.</summary>
    public static MapPackageInfo? ReadPacket(ReadOnlySpan<byte> data, bool validateDownloadUrl = true)
    {
        if (data.Length < 2 || data[0] != Control)
            return null;
        var r = new BitReader(data[1..]);
        return ReadBody(ref r, validateDownloadUrl);
    }

    /// <summary>Decode the body after the <see cref="Control"/> byte. Returns null on any malformed or unsafe field.</summary>
    public static MapPackageInfo? ReadBody(ref BitReader r, bool validateDownloadUrl = true)
    {
        int version = r.ReadByte();
        if (r.BadRead || version < Version)
            return null;

        string mapName = r.ReadString().Trim();
        string fileName = r.ReadString().Trim();
        string sha256 = r.ReadString().Trim().ToLowerInvariant();
        uint sizeLo = r.ReadULong();
        uint sizeHi = r.ReadULong();
        string downloadUrl = r.ReadString().Trim();
        if (r.BadRead)
            return null;

        if (!IsSafeMapName(mapName))
            return null;
        if (!IsSafePackageFileName(fileName))
            return null;
        if (sha256.Length > 0 && !AnnounceValidation.IsHexSha256(sha256))
            return null;

        ulong rawSize = sizeLo | ((ulong)sizeHi << 32);
        if (rawSize > (ulong)MapPackageDownloader.MaxPackageBytes)
            return null;

        if (string.IsNullOrEmpty(downloadUrl) || downloadUrl.Length > MapCatalogProtocol.DownloadUrlMaxLength)
            return null;
        if (validateDownloadUrl && MapCatalogValidation.ValidateDownloadUrl(downloadUrl) is not null)
            return null;

        return new MapPackageInfo(mapName, fileName, sha256, (long)rawSize, downloadUrl);
    }

    /// <summary>Validate a map stem (no path separators, traversal, or control characters).</summary>
    public static bool IsSafeMapName(string? mapName)
    {
        if (string.IsNullOrWhiteSpace(mapName) || mapName.Length > MaxMapNameLength)
            return false;
        if (mapName is "." or ".." || mapName.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (char c in mapName)
        {
            if (c < 0x20 || c == 0x7F || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                return false;
        }
        return true;
    }

    /// <summary>Validate a single <c>.pk3</c> file name (basename only, no directories or traversal).</summary>
    public static bool IsSafePackageFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > MapCatalogProtocol.PackageNameMaxLength)
            return false;
        if (!fileName.EndsWith(".pk3", StringComparison.OrdinalIgnoreCase))
            return false;
        if (fileName.Length <= 4) // just ".pk3"
            return false;
        if (fileName.StartsWith('.') || fileName.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (char c in fileName)
        {
            if (c < 0x20 || c == 0x7F || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                return false;
        }
        return true;
    }
}
