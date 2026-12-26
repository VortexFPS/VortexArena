using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VortexArena.Net;

/// <summary>What the game keeps about being signed in to one account server. A secret as a whole.</summary>
public sealed record StoredAccount(string AccountId, string SessionId, string Name, string AccessToken, DateTimeOffset AccessUntil, string RefreshToken)
{
    /// <summary>Records print their fields; these must never reach a log.</summary>
    public override string ToString() => "StoredAccount";
}

/// <summary>
/// The sign-in of one account server in one file of the user folder: encrypted for this Windows user (DPAPI), or readable by
/// this user only on other systems. Several copies of the game may run at once, so whoever changes it holds <see cref="LockAsync"/>.
/// </summary>
public sealed class AccountStore
{
    private readonly string _path;

    /// <param name="server">Part of the file name, so a token is never sent to another server than the one that gave it.</param>
    public AccountStore(string folder, string server) =>
        _path = Path.Combine(folder, "account-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(server)))[..16] + ".dat");

    public string FilePath => _path;

    /// <summary>Null when nobody is signed in, or when the file came from another computer or user and cannot be opened.</summary>
    public StoredAccount? Load()
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(_path);
            if (OperatingSystem.IsWindows()) bytes = Dpapi.Unprotect(bytes);
            return JsonSerializer.Deserialize<StoredAccount>(bytes) is { RefreshToken.Length: > 0 } had ? had : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public void Save(StoredAccount account)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(account);
        if (OperatingSystem.IsWindows()) bytes = Dpapi.Protect(bytes);
        string staging = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(staging, options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(staging, _path, overwrite: true);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    public void Clear() => File.Delete(_path);

    /// <summary>The lock file stays: removing it could take it from under a copy of the game that just opened it.</summary>
    public async Task<IDisposable> LockAsync(CancellationToken ct)
    {
        for (int tries = 0; ; tries++)
        {
            try { return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && tries < 300) { await Task.Delay(100, ct).ConfigureAwait(false); }
        }
    }

    private static class Dpapi
    {
        // Ties the file to its purpose: another program's DPAPI data pasted over it does not open.
        private static readonly byte[] Purpose = Encoding.ASCII.GetBytes("vortex-account-v1");
        private const int NoPrompt = 1;

        public static byte[] Protect(byte[] data) => Run(data, protect: true);
        public static byte[] Unprotect(byte[] data) => Run(data, protect: false);

        private static byte[] Run(byte[] data, bool protect)
        {
            GCHandle dataPin = GCHandle.Alloc(data, GCHandleType.Pinned), purposePin = GCHandle.Alloc(Purpose, GCHandleType.Pinned);
            try
            {
                var input = new Blob { Size = data.Length, Data = dataPin.AddrOfPinnedObject() };
                var purpose = new Blob { Size = Purpose.Length, Data = purposePin.AddrOfPinnedObject() };
                Blob output;
                bool done = protect
                    ? CryptProtectData(ref input, null, ref purpose, IntPtr.Zero, IntPtr.Zero, NoPrompt, out output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, ref purpose, IntPtr.Zero, IntPtr.Zero, NoPrompt, out output);
                if (!done) throw new CryptographicException(Marshal.GetLastPInvokeError());
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                LocalFree(output.Data);
                return result;
            }
            finally
            {
                dataPin.Free();
                purposePin.Free();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Blob { public int Size; public IntPtr Data; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref Blob input, string? description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
