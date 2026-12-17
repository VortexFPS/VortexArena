using System.Security.Cryptography;

namespace VortexArena.Net.Capture;

/// <summary>
/// [T65 x T75] A <c>.dem</c> the Demos menu lists lives in the game's file system (a loose file or inside a package),
/// but the capture runner and its render child open demos by OS path: the menu copies the recording into the user
/// folder's <c>capture/demos/&lt;content&gt;/&lt;name&gt;</c> first. The folder is named by content (the first 16 hex digits
/// of its SHA-256), so exporting the same demo twice reuses one file and two demos with one name never overwrite each
/// other's copy; the file keeps its name, which is what a camera-path script binds to (a staged copy under another
/// name would make every script for it warn "made for another demo").
/// </summary>
public static class CaptureDemoStaging
{
    /// <summary>The largest recording staged (DarkPlaces demos are a few MB to a few hundred).</summary>
    public const long MaxBytes = 1L << 31;

    /// <summary>Write <paramref name="bytes"/> (the demo <paramref name="name"/>) under <paramref name="directory"/>
    /// unless an identical copy is there; returns its path, or null with <paramref name="error"/>.</summary>
    public static string? Stage(ReadOnlySpan<byte> bytes, string name, string directory, out string? error)
    {
        error = null;
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
        {
            error = bytes.Length == 0 ? "the demo is empty" : "the demo is too large to stage";
            return null;
        }
        string stem = CaptureExportForm.SafeName(Path.GetFileNameWithoutExtension(name ?? ""));
        string ext = Path.GetExtension(name ?? "");
        if (ext.Length == 0 || ext.Length > 8)
            ext = ".dem";
        string hash = Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();
        string folder = Path.Combine(directory, hash);
        string path = Path.Combine(folder, stem + CaptureExportForm.SafeName(ext));
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length == bytes.Length)
                return path;
            Directory.CreateDirectory(folder);
            string temp = path + ".tmp";
            File.WriteAllBytes(temp, bytes.ToArray());
            File.Move(temp, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }
}
