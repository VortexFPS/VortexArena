using System.IO.Compression;
using System.Text;
using VortexArena.Common.Gameplay;
using VortexArena.Common.Gameplay.Prediction;
using VortexArena.Common.Services;

namespace VortexArena.Net;

/// <summary>
/// Server→client copy of every setting the shared weapon code reads: the <c>g_balance_&lt;weapon&gt;_*</c> values,
/// the shot and projectile rules, and the server's <c>sv_predict_*</c> switches. <see cref="PredictedWeaponSettings"/> lists them.
///
/// A client that predicts its own shots runs the same weapon code as the server
/// (planning/specs/predicted-weapons.md, section 4), so it has to use the same refire times, spreads, speeds and
/// ammo costs. Values travel as text, exactly as the server's cvars hold them, because both sides then parse
/// identical strings into identical floats. The block is sent once on join and again only when the server's
/// values change. It is a few kilobytes compressed.
///
/// The receiving side trusts nothing: a name outside the fixed filter, an oversized value or an oversized
/// block makes the whole message invalid, so a server cannot use it to write other client settings.
/// </summary>
public static class WeaponBalanceBlock
{
    public const int MaxEntries = 4096;
    public const int MaxValueLength = 256;
    public const int MaxTextBytes = 512 * 1024;
    public const int MaxCompressedBytes = 128 * 1024;

    /// <summary>Collect the covered settings out of <paramref name="names"/> as sorted <c>name value</c> lines.</summary>
    public static string Capture(IEnumerable<string> names, ICvarService cvars)
    {
        var sorted = new List<string>(1024);
        foreach (string name in names)
            if (PredictedWeaponSettings.Covers(name))
                sorted.Add(name);
        sorted.Sort(StringComparer.Ordinal);

        var text = new StringBuilder(sorted.Count * 48);
        foreach (string name in sorted)
        {
            string value = cvars.GetString(name);
            if (value.Length > MaxValueLength || value.AsSpan().ContainsAny('\n', '\r'))
                continue;
            text.Append(name).Append(' ').Append(value).Append('\n');
        }
        return text.ToString();
    }

    /// <summary>Content hash (FNV-1a) that decides whether a client needs the block again. Never 0.</summary>
    public static uint Hash(string text)
    {
        uint hash = 2166136261;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= 16777619;
        }
        return hash == 0 ? 1 : hash;
    }

    /// <summary>The compressed message body for <paramref name="text"/>.</summary>
    public static byte[] Pack(string text)
    {
        using var output = new MemoryStream();
        using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    /// <summary>
    /// Read a message body back into name/value pairs. Null when it is malformed, too large, or names anything the
    /// filter does not cover.
    /// </summary>
    public static List<KeyValuePair<string, string>>? Unpack(ReadOnlySpan<byte> packed)
    {
        if (packed.Length is 0 or > MaxCompressedBytes)
            return null;

        byte[] raw;
        try
        {
            using var input = new DeflateStream(new MemoryStream(packed.ToArray()), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = input.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (output.Length + read > MaxTextBytes)
                    return null;
                output.Write(chunk, 0, read);
            }
            raw = output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }

        var result = new List<KeyValuePair<string, string>>(1024);
        ReadOnlySpan<char> text = Encoding.UTF8.GetString(raw);
        while (text.Length > 0)
        {
            int end = text.IndexOf('\n');
            if (end < 0)
                return null; // every line is terminated, so this one was cut short
            ReadOnlySpan<char> line = text[..end];
            text = text[(end + 1)..];

            int space = line.IndexOf(' ');
            if (space <= 0 || space > PredictedWeaponSettings.MaxNameLength || line.Length - space - 1 > MaxValueLength
                || result.Count >= MaxEntries)
                return null;
            string name = line[..space].ToString();
            if (!PredictedWeaponSettings.Covers(name))
                return null;
            result.Add(new KeyValuePair<string, string>(name, line[(space + 1)..].ToString()));
        }
        return result;
    }
}

/// <summary>
/// The server's weapon settings laid over a remote client's own for the length of one connection. Puts the
/// client's values back when the connection ends, so a server's balance never leaks into a later local match.
/// Settings saved during the connection are the client's own as well: a player who quits from an Instagib server
/// must not find Instagib switched on for their own games.
/// </summary>
public sealed class WeaponBalanceOverlay
{
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    public bool Active => _names.Count > 0;

    public void Apply(ICvarService cvars, List<KeyValuePair<string, string>> values)
    {
        foreach ((string name, string value) in values)
        {
            if (!cvars.SetMapTemporary(name, value))
            {
                if (cvars.Has(name))
                    continue; // the player's build does not let it be changed
                cvars.Set(name, ""); // a setting this client has not heard of
                cvars.SetMapTemporary(name, value);
            }
            _names.Add(name);
        }
        Weapons.ConfigureAll();
    }

    public void Restore(ICvarService cvars)
    {
        if (_names.Count == 0)
            return;
        foreach (string name in _names)
            cvars.RestoreMapTemporary(name);
        _names.Clear();
        Weapons.ConfigureAll();
    }
}
