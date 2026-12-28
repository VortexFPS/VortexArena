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
    /// <summary>The largest recording staged (DarkPlaces demos are a few MB to a few hundred): a larger one is refused
    /// rather than copied, and the copy stops reading there.</summary>
    public const long MaxBytes = 1L << 30;

    /// <summary>Write <paramref name="bytes"/> (the demo <paramref name="name"/>) under <paramref name="directory"/>
    /// unless an identical copy is there; returns its path, or null with <paramref name="error"/>.</summary>
    public static string? Stage(ReadOnlySpan<byte> bytes, string name, string directory, out string? error)
    {
        using var source = new MemoryStream(bytes.ToArray(), writable: false);
        return Stage(source, name, directory, out error);
    }

    /// <summary>
    /// [T65 x T75] <see cref="Stage(ReadOnlySpan{byte}, string, string, out string?)"/> from a stream (a file in the
    /// game's file system, perhaps inside a package): copied to a temporary file while it is hashed (no second copy in
    /// memory, one pass over the bytes), then moved into its content-named folder — or dropped when an
    /// identical copy is there already. Reads at most <paramref name="maxBytes"/> (<see cref="MaxBytes"/>) + one buffer.
    /// Blocking: the menu calls it off the main thread.
    /// </summary>
    public static string? Stage(Stream source, string name, string directory, out string? error, long maxBytes = MaxBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        error = null;
        string stem = CaptureExportForm.SafeName(Path.GetFileNameWithoutExtension(name ?? ""));
        string ext = Path.GetExtension(name ?? "");
        if (ext.Length == 0 || ext.Length > 8)
            ext = ".dem";
        string? temp = null;
        try
        {
            Directory.CreateDirectory(directory);
            temp = Path.Combine(directory, ".incoming-" + Guid.NewGuid().ToString("N") + ".tmp");
            long length = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[1 << 16];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    length += read;
                    if (length > maxBytes)
                    {
                        error = $"the demo is too large to stage (over {Math.Max(1, maxBytes >> 20)} MB)";
                        return null;
                    }
                    hash.AppendData(buffer, 0, read);
                    target.Write(buffer, 0, read);
                }
            }
            if (length == 0)
            {
                error = "the demo is empty";
                return null;
            }
            string digest = Convert.ToHexString(hash.GetHashAndReset())[..16].ToLowerInvariant();
            string folder = Path.Combine(directory, digest);
            string path = Path.Combine(folder, stem + CaptureExportForm.SafeName(ext));
            if (File.Exists(path) && new FileInfo(path).Length == length)
                return path;
            Directory.CreateDirectory(folder);
            File.Move(temp, path, overwrite: true);
            temp = null;
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}

/// <summary>
/// [T65 x T75] The staged copies made in this process, by the demo's path in the game's file system: opening the
/// export dialog again for the same demo reuses its copy without reading or hashing the recording again (it is
/// checked to still be there). Thread-safe: the menu stages off its main thread.
/// </summary>
public sealed class CaptureDemoStagingCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _staged = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The staged copy of <paramref name="demo"/>, staging it with <paramref name="stage"/> when there is
    /// none yet (or it was deleted); <paramref name="stage"/> is not called on a hit.</summary>
    public string? GetOrStage(string demo, Func<(string? Path, string? Error)> stage, out string? error)
    {
        ArgumentNullException.ThrowIfNull(stage);
        error = null;
        if (_staged.TryGetValue(demo, out string? known) && File.Exists(known))
            return known;
        (string? path, error) = stage();
        if (path is not null)
            _staged[demo] = path;
        return path;
    }
}
